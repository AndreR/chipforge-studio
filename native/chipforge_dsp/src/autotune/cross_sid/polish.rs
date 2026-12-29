use crate::autotune::eval::{
    build_gpu_note_job_with_filter, combine_mix_raw_peak, cuda_should_batch_note_jobs,
    eval_filter_list_against_fixed, eval_layer_against_fixed, eval_rendered_layer_vols,
    eval_rendered_layer_vols_ex, render_layer_wavs_with_peak, strip_ringmod_sync_bits,
    try_eval_cross_sid_mix_batches_cuda, try_render_note_jobs_cuda,
};
use crate::autotune::seeds::clamp_cmd_setsr_invariant;
use super::*;
use super::seeds::{detect_signal_delay_frames_from_features, SelectedSeedTuple};
use super::screen::{CrossSidEvalEnv, CrossSidFixedAnchor};

pub(super) struct CrossSidLayerPolishCfg {
    pub(super) init_g: SidGenome,
    pub(super) init_f: FilterSpec,
    pub(super) init_detune: f32,
    pub(super) init_vol: u8,
    pub(super) init_l: f32,
    pub(super) allow_ringmod_sync: bool,
    pub(super) allow_detune: bool,
}

pub(super) fn polish_cross_sid_layer(
    cfg: CrossSidLayerPolishCfg,
    anchor: &CrossSidFixedAnchor<'_>,
    primary_g1_if_fixed: Option<&SidGenome>,
    env: &CrossSidEvalEnv<'_>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    polish_cross_sid_layer_capped(cfg, anchor, primary_g1_if_fixed, env, None)
}

fn push_cross_sid_filter_mode_cands(
    best_f: &FilterSpec,
    active_mask: u8,
    push_f: &mut impl FnMut(usize, FilterSpec),
) {
    if best_f.filt_enabled != 0 {
        for &mode in &[0x90u8, 0xA0, 0xC0, 0xB0] {
            if mode != best_f.filt_mode {
                let mut f = *best_f;
                f.filt_mode = mode;
                f.filt_voice_mask = active_mask;
                push_f(0, f);
            }
        }
        let mut dry_f = *best_f;
        dry_f.filt_enabled = 0;
        push_f(0, dry_f);
    } else {
        for &mode in &[0x90u8, 0xA0, 0xC0] {
            for &cut in &[0x38u8, 0x60, 0x90] {
                push_f(
                    0,
                    FilterSpec {
                        filt_enabled: 1,
                        filt_mode: mode,
                        filt_cutoff: cut,
                        filt_res: 2,
                        filt_voice_mask: active_mask,
                        ..FilterSpec::default()
                    },
                );
            }
        }
    }
}

fn push_cross_sid_cutoff_cands(
    cur_f: &FilterSpec,
    deltas: &[i32],
    push_f: &mut impl FnMut(usize, FilterSpec),
) {
    for &dc in deltas {
        let mut f = *cur_f;
        f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
        push_f(1, f);
    }
}

fn push_cross_sid_res_cands(
    cur_f: &FilterSpec,
    skip_same: bool,
    push_f: &mut impl FnMut(usize, FilterSpec),
) {
    let kt = cur_f.filt_res & 0xF0;
    for r in 0u8..=15u8 {
        let cand_res = kt | (r & 0x0F);
        if !skip_same || cand_res != cur_f.filt_res {
            let mut f = *cur_f;
            f.filt_res = cand_res;
            push_f(2, f);
        }
    }
}

fn push_cross_sid_filter_env_cands(
    cur_f: &FilterSpec,
    extra_cut_deltas: &[i32],
    push_f: &mut impl FnMut(usize, FilterSpec),
) {
    if !extra_cut_deltas.is_empty() {
        push_cross_sid_cutoff_cands(cur_f, extra_cut_deltas, push_f);
    }
    if cur_f.filt_env_ticks > 0 {
        for ds in [-24i32, -12, 12, 24] {
            let mut f = *cur_f;
            f.filt_env_start = ((f.filt_env_start as i32) + ds).clamp(0x10, 0xF8) as u8;
            push_f(3, f);
        }
        for &step in &[-14i8, -11, -8, -5, -3, 3, 6, 10] {
            let mut f = *cur_f;
            f.filt_env_step = step;
            push_f(3, f);
        }
        for &ticks in &[8u8, 14, 20, 28] {
            let mut f = *cur_f;
            f.filt_env_ticks = ticks;
            push_f(3, f);
        }
        let mut f_no_env = *cur_f;
        f_no_env.filt_env_ticks = 0;
        f_no_env.filt_env_start = 0;
        f_no_env.filt_env_step = 0;
        push_f(3, f_no_env);
    } else if (cur_f.filt_mode & 0x10) != 0 {
        for &start_c in &[0xA0u8, 0xD0] {
            for &step in &[-6i8, -10] {
                let mut f = *cur_f;
                f.filt_env_start = start_c;
                f.filt_env_ticks = 14;
                f.filt_env_step = step;
                push_f(3, f);
            }
        }
    }
}

fn build_cross_sid_filter_cands(best_f: &FilterSpec, active_mask: u8) -> Vec<(usize, FilterSpec)> {
    let mut f_tagged: Vec<(usize, FilterSpec)> = Vec::with_capacity(64);
    let mut seen_f: HashSet<Option<FilterCacheKey>> = HashSet::new();
    let mut push_f = |ax: usize, f: FilterSpec| {
        let k = filter_cache_key(&f);
        if seen_f.insert(k) {
            f_tagged.push((ax, f));
        }
    };
    push_cross_sid_filter_mode_cands(best_f, active_mask, &mut push_f);
    if best_f.filt_enabled != 0 {
        push_cross_sid_cutoff_cands(
            best_f,
            &[-32, -24, -16, -12, -8, -6, -4, -3, -2, 2, 3, 4, 6, 8, 12, 16, 24, 32],
            &mut push_f,
        );
        push_cross_sid_res_cands(best_f, true, &mut push_f);
        push_cross_sid_filter_env_cands(best_f, &[], &mut push_f);
    }
    f_tagged
}

fn push_cross_sid_ad_s_cands(
    best_g: &SidGenome,
    ms: i32,
    push_g: &mut impl FnMut(usize, SidGenome),
) {
    let base_a = ((best_g.ad >> 4) & 0x0F) as i32;
    let base_d = (best_g.ad & 0x0F) as i32;
    let base_s = ((best_g.sr >> 4) & 0x0F) as i32;
    let base_r = (best_g.sr & 0x0F) as i32;
    for da in -2i32..=2 {
        for dd in -2i32..=2 {
            if da == 0 && dd == 0 {
                continue;
            }
            let mut c = *best_g;
            c.ad = (((base_a + da).clamp(0, 11) as u8) << 4)
                | ((base_d + dd).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut c, ms);
            clamp_cmd_setsr_invariant(&mut c);
            push_g(0, c);
        }
    }
    for ds in -2i32..=2 {
        if ds == 0 {
            continue;
        }
        let mut c = *best_g;
        c.sr = (((base_s + ds).clamp(0, 15) as u8) << 4) | (base_r as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        push_g(0, c);
    }
}

fn push_cross_sid_r_cands(
    best_g: &SidGenome,
    ms: i32,
    push_g: &mut impl FnMut(usize, SidGenome),
) {
    let cur_s = best_g.sr & 0xF0;
    let base_r = (best_g.sr & 0x0F) as i32;
    for dr in -2i32..=2 {
        if dr == 0 {
            continue;
        }
        let mut c = *best_g;
        c.sr = cur_s | ((base_r + dr).clamp(0, 15) as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        push_g(1, c);
    }
}

fn push_cross_sid_pw_cands(
    best_g: &SidGenome,
    deltas: &[i32],
    push_g: &mut impl FnMut(usize, SidGenome),
) {
    if best_g.pt_len > 0 {
        return;
    }
    for &dpw in deltas {
        let mut c = *best_g;
        c.pt_init = ((c.pt_init as i32) + dpw).clamp(0x0040, 0x0FC0) as u16;
        sanitize_pulsetable(&mut c);
        push_g(2, c);
    }
}

fn push_cross_sid_lfo_cands(
    best_g: &SidGenome,
    push_g: &mut impl FnMut(usize, SidGenome),
) {
    if best_g.pt_len > 0 {
        return;
    }
    for &spd in &[0u8, 2, 4, 8] {
        let mut c = *best_g;
        c.pt_lfo_speed = spd;
        c.pt_lfo_ticks = if spd > 0 && c.pt_lfo_ticks == 0 {
            28
        } else {
            c.pt_lfo_ticks
        };
        sanitize_pulsetable(&mut c);
        push_g(3, c);
    }
}

fn push_cross_sid_wave_cands(
    best_g: &SidGenome,
    ms: i32,
    allow_ringmod_sync: bool,
    push_g: &mut impl FnMut(usize, SidGenome),
) {
    let ms_scale = if ms == 0 { 0.5f64 } else { ms.max(1) as f64 };
    let wn = (best_g.wt_len as usize).min(16);

    if wn > 1 {
        // Multi-row WT polish: mutate active rows in place while preserving leading silent delay rows.
        let mut first_active = 0usize;
        while first_active + 1 < wn && (best_g.wt_wave[first_active] == 0x00 || (best_g.wt_wave[first_active] <= 0x0F && best_g.wt_note[first_active] == 0x80)) {
            first_active += 1;
        }
        let body_waves: &[u8] = if allow_ringmod_sync {
            &[0x11, 0x21, 0x41, 0x51, 0x61]
        } else {
            &[0x11, 0x21, 0x41, 0x51, 0x61, 0x81]
        };
        let mut last_wave_idx: Option<usize> = None;
        for i in first_active..wn {
            let wb = best_g.wt_wave[i];
            let nb = best_g.wt_note[i];
            if (0x10..0xF0).contains(&wb) {
                last_wave_idx = Some(i);
                for &w in body_waves {
                    if w == wb || (!allow_ringmod_sync && (w & 0x06) != 0) {
                        continue;
                    }
                    let mut c = *best_g;
                    c.wt_wave[i] = w;
                    if w == 0x81 && nb < 0x80 {
                        c.wt_note[i] = 0x80 | 58;
                    } else if w != 0x81 && nb >= 0x80 {
                        c.wt_note[i] = 0x00;
                    }
                    sanitize_pulsetable(&mut c);
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    push_g(4, c);
                }
                if (wb & 0x80) == 0 {
                    for &n_off in &[0x00u8, 0x0C, 0x18] {
                        if n_off != nb {
                            let mut c = *best_g;
                            c.wt_note[i] = n_off;
                            enforce_nohr_noise_invariant(&mut c, ms);
                            clamp_cmd_setsr_invariant(&mut c);
                            push_g(4, c);
                        }
                    }
                }
            } else if (1..=0x0F).contains(&wb) && nb == 0x80 {
                for &dt in &[1u8, 2, 4] {
                    let nd = ((dt as f64 * ms_scale).round() as i32).clamp(1, 0x0F) as u8;
                    if nd != wb {
                        let mut c = *best_g;
                        c.wt_wave[i] = nd;
                        enforce_nohr_noise_invariant(&mut c, ms);
                        clamp_cmd_setsr_invariant(&mut c);
                        push_g(4, c);
                    }
                }
            } else if wb == 0xF6 {
                let r_k = nb & 0x0F;
                for &s_k in &[0u8, 3, 6, 9] {
                    let n_sr = (s_k << 4) | r_k;
                    if n_sr != nb {
                        let mut c = *best_g;
                        c.wt_note[i] = n_sr;
                        clamp_cmd_setsr_invariant(&mut c);
                        push_g(4, c);
                    }
                }
            }
        }
        // Offer collapse back to single sustained row when a simpler patch wins.
        if let Some(wi) = last_wave_idx {
            let mut c = *best_g;
            let keep_w = c.wt_wave[wi];
            let keep_n = c.wt_note[wi];
            let delay_prefix: Vec<(u8, u8)> = (0..first_active)
                .map(|i| (c.wt_wave[i], c.wt_note[i]))
                .collect();
            let mut rows = delay_prefix;
            rows.push((keep_w, keep_n));
            if rows.len() < wn {
                set_wt_rows_with_loop(&mut c, &rows, -1);
                sanitize_pulsetable(&mut c);
                enforce_nohr_noise_invariant(&mut c, ms);
                clamp_cmd_setsr_invariant(&mut c);
                push_g(4, c);
            }
        }
        return;
    }

    let cur_w = best_g.wt_wave[0];
    let cur_n = best_g.wt_note[0];
    if (cur_w & 0x80) != 0 {
        for &n_off in &[0x00u8, 0x80 | 36, 0x80 | 48, 0x80 | 58, 0x80 | 68, 0x80 | 78] {
            if n_off != cur_n {
                let mut c = *best_g;
                c.wt_note[0] = n_off;
                enforce_nohr_noise_invariant(&mut c, ms);
                clamp_cmd_setsr_invariant(&mut c);
                push_g(4, c);
            }
        }
    } else if allow_ringmod_sync && (cur_w & 0x06) != 0 {
        for &cstep in &[-4i32, -3, -2, -1, 1, 2, 3, 4] {
            let mut c = *best_g;
            c.ring_mod_ratio =
                (c.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
            push_g(4, c);
        }
        for &n_off in &[0x00u8, 0x0C] {
            if n_off != cur_n {
                let mut c = *best_g;
                c.wt_note[0] = n_off;
                push_g(4, c);
            }
        }
    } else {
        for &w in &[0x11u8, 0x21, 0x41, 0x51, 0x61] {
            for &n_off in &[0x00u8, 0x0C, 0x13, 0x18] {
                if w == cur_w && n_off == cur_n {
                    continue;
                }
                let mut c = *best_g;
                c.wt_wave[0] = w;
                c.wt_note[0] = n_off;
                sanitize_pulsetable(&mut c);
                enforce_nohr_noise_invariant(&mut c, ms);
                clamp_cmd_setsr_invariant(&mut c);
                push_g(4, c);
            }
        }
        // Compact RingMod/Sync-free multi-row WT seeds for secondary Cross-SID layers
        if !allow_ringmod_sync {
            let d1 = ((2.0 * ms_scale).round() as i32).clamp(1, 0x0F) as u8;
            let r_k = best_g.sr & 0x0F;
            let body_w = cur_w & !0x06;
            let multi_seeds: [&[(u8, u8)]; 4] = [
                &[(0x81, 0x80 | 60), (body_w, cur_n)],
                &[(0x21, cur_n), (d1, 0x80), (0x11, cur_n)],
                &[(0x41, cur_n), (d1, 0x80), (0x11, cur_n)],
                &[(body_w, cur_n), (d1, 0x80), (0xF6, (3u8 << 4) | r_k)],
            ];
            for rows in multi_seeds {
                let mut c = *best_g;
                set_wt_rows_with_loop(&mut c, rows, -1);
                sanitize_pulsetable(&mut c);
                enforce_nohr_noise_invariant(&mut c, ms);
                clamp_cmd_setsr_invariant(&mut c);
                push_g(4, c);
            }
        }
    }
}

fn build_cross_sid_genome_cands(
    best_g: &SidGenome,
    best_detune: f32,
    ms: i32,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    has_primary_g1: bool,
) -> Vec<(usize, SidGenome, f32)> {
    let mut g_cands: Vec<(usize, SidGenome, f32)> = Vec::with_capacity(140);
    {
        let mut push_g = |ax: usize, c: SidGenome| g_cands.push((ax, c, best_detune));
        push_cross_sid_ad_s_cands(best_g, ms, &mut push_g);
        push_cross_sid_r_cands(best_g, ms, &mut push_g);
        if genome_uses_pulse(best_g) {
            push_cross_sid_pw_cands(
                best_g,
                &[-192, -96, -64, -32, -16, -8, 8, 16, 32, 64, 96, 192],
                &mut push_g,
            );
            push_cross_sid_lfo_cands(best_g, &mut push_g);
        }
        push_cross_sid_wave_cands(best_g, ms, allow_ringmod_sync, &mut push_g);
    }
    if allow_detune {
        for &d in &[-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0] {
            if (d - best_detune).abs() > 1e-3 {
                g_cands.push((5, *best_g, d));
            }
        }
    }
    if has_primary_g1 {
        for d in 1u8..=3u8 {
            g_cands.push((6, with_silent_delay(best_g, d), best_detune));
        }
    }
    g_cands
}

fn build_cross_sid_follow_cands(
    best_g: &SidGenome,
    best_detune: f32,
    g_best_g: &SidGenome,
    g_best_det: f32,
    axis_best: &[(f32, Option<(SidGenome, f32)>); 7],
    ms: i32,
) -> Vec<(usize, SidGenome, f32)> {
    let mut follow_cands: Vec<(usize, SidGenome, f32)> = Vec::new();
    if let Some((dg, ddet)) = axis_best[6].1 {
        if (dg, ddet) == (*g_best_g, g_best_det) {
            let d_a = (dg.ad >> 4) & 0x0F;
            let d_d = dg.ad & 0x0F;
            for dd in [-2i32, -1, 1, 2] {
                let mut cg = dg;
                cg.ad = (d_a << 4) | (((d_d as i32) + dd).clamp(0, 15) as u8);
                enforce_nohr_noise_invariant(&mut cg, ms);
                clamp_cmd_setsr_invariant(&mut cg);
                follow_cands.push((6, cg, ddet));
            }
        }
    }
    let mut combo_g = *best_g;
    let mut combo_det = best_detune;
    if let Some((g, _)) = axis_best[0].1 {
        combo_g.ad = g.ad;
        combo_g.sr = (g.sr & 0xF0) | (combo_g.sr & 0x0F);
    }
    if let Some((g, _)) = axis_best[1].1 {
        combo_g.sr = (combo_g.sr & 0xF0) | (g.sr & 0x0F);
    }
    if let Some((g, _)) = axis_best[2].1 {
        combo_g.pt_init = g.pt_init;
    }
    if let Some((g, _)) = axis_best[3].1 {
        combo_g.pt_lfo_speed = g.pt_lfo_speed;
        combo_g.pt_lfo_ticks = g.pt_lfo_ticks;
    }
    if let Some((_, det)) = axis_best[5].1 {
        combo_det = det;
    }
    sanitize_pulsetable(&mut combo_g);
    enforce_nohr_noise_invariant(&mut combo_g, ms);
    clamp_cmd_setsr_invariant(&mut combo_g);
    if combo_g != *best_g || (combo_det - best_detune).abs() > 1e-3 {
        follow_cands.push((0, combo_g, combo_det));
    }
    if let Some((wf_g, _)) = axis_best[4].1 {
        let mut combo_wf = combo_g;
        combo_wf.wt_len = wf_g.wt_len;
        combo_wf.wt_loop = wf_g.wt_loop;
        combo_wf.wt_wave = wf_g.wt_wave;
        combo_wf.wt_note = wf_g.wt_note;
        combo_wf.ring_mod_ratio = wf_g.ring_mod_ratio;
        sanitize_pulsetable(&mut combo_wf);
        enforce_nohr_noise_invariant(&mut combo_wf, ms);
        clamp_cmd_setsr_invariant(&mut combo_wf);
        if combo_wf != combo_g {
            follow_cands.push((4, combo_wf, combo_det));
        }
    }
    if follow_cands.len() == 1 {
        let (ax, cg, det) = follow_cands[0];
        let base_d = (cg.ad & 0x0F) as i32;
        let base_a = (cg.ad >> 4) & 0x0F;
        for dd in [-1i32, 1] {
            let mut nb = cg;
            nb.ad = (base_a << 4) | ((base_d + dd).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut nb, ms);
            clamp_cmd_setsr_invariant(&mut nb);
            follow_cands.push((ax, nb, det));
        }
    }
    follow_cands
}

fn dedup_cross_sid_gd_cands(
    cands_in: Vec<(usize, SidGenome, f32)>,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    multispeed: i32,
) -> Vec<(usize, SidGenome, f32)> {
    let mut clean: Vec<(usize, SidGenome, f32)> = Vec::with_capacity(cands_in.len());
    let mut seen_gd: HashSet<(GenomeCacheKey, i32)> = HashSet::new();
    for (ax, mut cg, det) in cands_in {
        if !allow_ringmod_sync {
            strip_ringmod_sync_bits(&mut cg);
        }
        let det_use = if allow_detune { det } else { 0.0 };
        let k = (genome_cache_key(&cg, 1, multispeed), (det_use * 100.0).round() as i32);
        if seen_gd.insert(k) {
            clean.push((ax, cg, det_use));
        }
    }
    clean
}

/// Lockstep GPU polishing for Top-K Cross-SID candidate seeds sharing the same fixed anchor.
/// Batches each coordinate phase (`Phase F`, `Phase V`, `Phase G`, `G follow-up`, final `polish_vol`)
/// across all active seeds into single `try_eval_cross_sid_mix_batches_cuda` calls while preserving
/// per-seed convergence and the `best_l * 1.35 + 0.05` relative pruning cap.
#[allow(clippy::too_many_arguments)]
pub(super) fn polish_cross_sid_seeds_multi_anchor_lockstep(
    groups: &[CrossSidPolishGroup<'_>],
    seeds_by_group: Vec<Vec<SelectedSeedTuple>>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> Vec<SelectedSeedTuple> {
    debug_assert_eq!(groups.len(), seeds_by_group.len());
    let run_sequential_group = |group_idx: usize,
                                seeds: Vec<SelectedSeedTuple>,
                                init_best_l: f32| {
        let (fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum, primary_g1, subprog) =
            groups[group_idx];
        let mut best_l = init_best_l;
        let mut best_g = SidGenome::default();
        let mut best_f = FilterSpec::default();
        let mut best_det = 0.0f32;
        let mut best_vol = 15u8;
        let n_top = seeds.len().max(1);
        for (seed_i, (init_l, init_g, init_f, init_det, init_vol)) in seeds.into_iter().enumerate() {
            if let Some((st, p_lo, p_hi)) = subprog {
                let mid_p = p_lo + (p_hi.saturating_sub(p_lo)) / 2;
                let pct = mid_p + (((seed_i + 1) * (p_hi.saturating_sub(mid_p) as usize)) / n_top) as u8;
                report_subprogress(st, pct, 1, 1, best_l);
            }
            let cap_opt = if best_l.is_finite() { Some(best_l * 1.35 + 0.05) } else { None };
            let anchor = CrossSidFixedAnchor {
                fixed_sum_wavs,
                fixed_peaks,
                fixed_raw_peaks,
                fixed_gain_sum,
            };
            let eval_env = CrossSidEvalEnv {
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
            };
            let (pl, pg, pf, pdet, pvol) = polish_cross_sid_layer_capped(
                CrossSidLayerPolishCfg {
                    init_g,
                    init_f,
                    init_detune: init_det,
                    init_vol,
                    init_l,
                    allow_ringmod_sync: false,
                    allow_detune: true,
                },
                &anchor,
                Some(primary_g1),
                &eval_env,
                cap_opt,
            );
            if pl < best_l {
                best_l = pl;
                best_g = pg;
                best_f = pf;
                best_det = pdet;
                best_vol = pvol;
            }
        }
        (best_l, best_g, best_f, best_det, best_vol)
    };

    let n_groups = groups.len();
    if n_groups == 0 {
        return Vec::new();
    }
    let total_seeds: usize = seeds_by_group.iter().map(|v| v.len()).sum();
    if total_seeds == 0 {
        return vec![(f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15); n_groups];
    }
    let coalesce_cuda = !samples.is_empty()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval());
    if total_seeds == 1 || !coalesce_cuda {
        return seeds_by_group
            .into_iter()
            .enumerate()
            .map(|(gi, seeds)| {
                if seeds.is_empty() {
                    (f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15)
                } else {
                    run_sequential_group(gi, seeds, f32::INFINITY)
                }
            })
            .collect();
    }

    let fixed_groups: Vec<super::super::eval::FixedLayerAudioGroup<'_>> = groups
        .iter()
        .map(|&(fw, fp, frp, fg, _, _)| (fw, fp, frp, fg))
        .collect();

    struct SeedState {
        group_idx: usize,
        is_group_leader: bool,
        active: bool,
        pruned: bool,
        best_l: f32,
        best_g: SidGenome,
        best_f: FilterSpec,
        best_det: f32,
        best_vol: u8,
        last_vol_pol_key: Option<(SidGenome, FilterSpec, u32)>,
        round_start_l: f32,
    }

    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);

    let mut states: Vec<SeedState> = Vec::with_capacity(total_seeds);
    for (gi, seeds) in seeds_by_group.into_iter().enumerate() {
        for (seed_i, (l, mut g, f, det, vol)) in seeds.into_iter().enumerate() {
            strip_ringmod_sync_bits(&mut g);
            states.push(SeedState {
                group_idx: gi,
                is_group_leader: seed_i == 0,
                active: true,
                pruned: false,
                best_l: l,
                best_g: g,
                best_f: f,
                best_det: det,
                best_vol: vol.clamp(1, 15),
                last_vol_pol_key: None,
                round_start_l: l,
            });
        }
    }

    let fallback_remaining = |st_vec: &[SeedState]| -> Vec<(f32, SidGenome, FilterSpec, f32, u8)> {
        let mut out = Vec::with_capacity(n_groups);
        for gi in 0..n_groups {
            let mut best_l = f32::INFINITY;
            let mut best_g = SidGenome::default();
            let mut best_f = FilterSpec::default();
            let mut best_det = 0.0f32;
            let mut best_vol = 15u8;
            let mut remaining: Vec<(f32, SidGenome, FilterSpec, f32, u8)> = Vec::new();
            for s in st_vec.iter().filter(|s| s.group_idx == gi) {
                if s.pruned {
                    continue;
                }
                let needs_vol_pol = s.last_vol_pol_key != Some((s.best_g, s.best_f, s.best_det.to_bits()));
                if s.active || needs_vol_pol {
                    remaining.push((s.best_l, s.best_g, s.best_f, s.best_det, s.best_vol));
                } else if s.best_l < best_l {
                    best_l = s.best_l;
                    best_g = s.best_g;
                    best_f = s.best_f;
                    best_det = s.best_det;
                    best_vol = s.best_vol;
                }
            }
            if !remaining.is_empty() {
                remaining.sort_by(|a, b| a.0.total_cmp(&b.0));
                let (rl, rg, rf, rdet, rvol) = run_sequential_group(gi, remaining, best_l);
                if rl < best_l {
                    best_l = rl;
                    best_g = rg;
                    best_f = rf;
                    best_det = rdet;
                    best_vol = rvol;
                }
            }
            out.push((best_l, best_g, best_f, best_det, best_vol));
        }
        out
    };

    let prune_by_rel_cap = |st_vec: &mut [SeedState]| {
        let mut group_best = vec![f32::INFINITY; n_groups];
        for s in st_vec.iter() {
            if s.best_l < group_best[s.group_idx] {
                group_best[s.group_idx] = s.best_l;
            }
        }
        for s in st_vec.iter_mut() {
            // Keep each anchor's top-ranked seed unpruned, matching sequential `cap_opt = None` for seed 0.
            if s.is_group_leader {
                continue;
            }
            let gb = group_best[s.group_idx];
            if gb.is_finite() {
                let cap = gb * 1.35 + 0.05;
                if s.active && s.best_l > cap {
                    s.active = false;
                    s.pruned = true;
                }
            }
        }
    };

    let report_pct = |pct: u8, st_vec: &[SeedState]| {
        for (gi, g) in groups.iter().enumerate() {
            if let Some((st, p_lo, p_hi)) = g.5 {
                let cur_best = st_vec
                    .iter()
                    .filter(|s| s.group_idx == gi)
                    .map(|s| s.best_l)
                    .fold(f32::INFINITY, f32::min);
                let mapped = p_lo + (((p_hi.saturating_sub(p_lo) as usize) * (pct as usize)) / 100) as u8;
                report_subprogress(st, mapped, 1, 1, cur_best);
            }
        }
    };

    let push_vf_filter_jobs = |jobs: &mut Vec<crate::cuda_backend::GpuNoteJob>,
                               vf_cache: &[crate::sid_model::VoiceFrameSequence],
                               g: &SidGenome,
                               fs: &FilterSpec| {
        let f_opt = active_filter_opt(fs);
        for (s_idx, s) in samples.iter().enumerate() {
            jobs.push(build_gpu_note_job_with_filter(
                &vf_cache[s_idx],
                g,
                f_opt,
                renderer,
                true,
                s.midi_pitch,
            ));
        }
    };

    for round in 0..2 {
        if !states.iter().any(|s| s.active) {
            break;
        }
        for s in states.iter_mut() {
            if s.active {
                s.round_start_l = s.best_l;
            }
        }

        // Phase F: single batched GPU launch across all active seeds (cache VFs for Phase V reuse)
        let mut round_vf_cache: Vec<Option<Vec<crate::sid_model::VoiceFrameSequence>>> =
            (0..states.len()).map(|_| None).collect();
        type LockstepFilterBatchMeta = (usize, Vec<(usize, FilterSpec)>, usize, usize);
        let mut f_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
        let mut f_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
        let mut f_meta: Vec<LockstepFilterBatchMeta> = Vec::new();
        let mut f_group_base = 0usize;
        for (si, st) in states.iter().enumerate() {
            if !st.active {
                continue;
            }
            let active_mask = (1u8 << (st.best_g.role_ch & 0x07)) | st.best_f.filt_voice_mask | 0x07;
            let f_tagged = build_cross_sid_filter_cands(&st.best_f, active_mask);
            if f_tagged.is_empty() {
                continue;
            }
            let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames_ex(
                        &st.best_g,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        st.best_det,
                    )
                })
                .collect();
            let res_start = f_mix_cands.len();
            for &(_, fs) in &f_tagged {
                push_vf_filter_jobs(&mut f_jobs, &vf_cache, &st.best_g, &fs);
                f_mix_cands.push((f_group_base, st.group_idx, st.best_vol, groups[st.group_idx].4));
                f_group_base += 1;
            }
            let res_end = f_mix_cands.len();
            f_meta.push((si, f_tagged, res_start, res_end));
            if round == 0 {
                round_vf_cache[si] = Some(vf_cache);
            }
        }

        let mut pending_combo_fs: Vec<Option<FilterSpec>> = vec![None; states.len()];
        let mut ran_phase_f: Vec<bool> = vec![false; states.len()];
        if !f_mix_cands.is_empty() {
            let _ts = CrossSidTraceScope::enter("eval_f_cands");
            let Some(f_losses) = try_eval_cross_sid_mix_batches_cuda(
                &f_jobs,
                &fixed_groups,
                &f_mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) else {
                return fallback_remaining(&states);
            };
            for (si, f_tagged, res_start, res_end) in f_meta {
                ran_phase_f[si] = true;
                let st = &mut states[si];
                let mut axis_f: [(f32, Option<FilterSpec>); 4] = [(st.best_l, None); 4];
                let mut f_best_l = st.best_l;
                let mut f_best = st.best_f;
                for (&(ax, fs), &fl) in f_tagged.iter().zip(f_losses[res_start..res_end].iter()) {
                    if fl < f_best_l {
                        f_best_l = fl;
                        f_best = fs;
                    }
                    if fl < axis_f[ax].0 {
                        axis_f[ax] = (fl, Some(fs));
                    }
                }
                if f_best.filt_enabled != 0 && st.best_f.filt_enabled != 0 {
                    let n_f_imp = (1..=3).filter(|&ax| axis_f[ax].1.is_some()).count();
                    if n_f_imp >= 2 {
                        let mut combo_f = st.best_f;
                        if let Some(fc) = axis_f[1].1 {
                            combo_f.filt_cutoff = fc.filt_cutoff;
                        }
                        if let Some(fr) = axis_f[2].1 {
                            combo_f.filt_res = fr.filt_res;
                        }
                        if let Some(fe) = axis_f[3].1 {
                            combo_f.filt_env_start = fe.filt_env_start;
                            combo_f.filt_env_ticks = fe.filt_env_ticks;
                            combo_f.filt_env_step = fe.filt_env_step;
                        }
                        if combo_f != f_best && combo_f != st.best_f {
                            pending_combo_fs[si] = Some(combo_f);
                        }
                    }
                }
                if f_best_l < st.best_l {
                    st.best_l = f_best_l;
                    st.best_f = f_best;
                }
            }
        }

        // Phase V (round 0 only): single batched GPU launch across all active seeds
        if round == 0 {
            type LockstepVolBatchMeta = (usize, Vec<u8>, Option<FilterSpec>, Vec<u8>, usize, usize, usize, FilterSpec);
            let mut v_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
            let mut v_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
            let mut v_meta: Vec<LockstepVolBatchMeta> = Vec::new();
            let mut v_group_base = 0usize;
            for (si, st) in states.iter().enumerate() {
                if !st.active {
                    continue;
                }
                let vf_owned;
                let vf_cache: &[crate::sid_model::VoiceFrameSequence] = match &round_vf_cache[si] {
                    Some(c) => c.as_slice(),
                    None => {
                        vf_owned = samples
                            .iter()
                            .map(|s| {
                                renderer.build_voice_frames_ex(
                                    &st.best_g,
                                    s.midi_pitch,
                                    s.gate_sec as f64,
                                    s.velocity_dyn as f64,
                                    1,
                                    true,
                                    None,
                                    exact_sec,
                                    st.best_det,
                                )
                            })
                            .collect::<Vec<_>>();
                        vf_owned.as_slice()
                    }
                };
                let g_base = v_group_base;
                push_vf_filter_jobs(&mut v_jobs, vf_cache, &st.best_g, &st.best_f);
                v_group_base += 1;
                let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != st.best_vol).collect();
                let v_start = v_mix_cands.len();
                for &v in &v_cands {
                    v_mix_cands.push((g_base, st.group_idx, v, groups[st.group_idx].4));
                }
                let v_mid = v_mix_cands.len();
                let mut combo_vols: Vec<u8> = Vec::new();
                let combo_f_opt = if ran_phase_f[si] { pending_combo_fs[si] } else { None };
                if let Some(cf) = combo_f_opt {
                    let g_cf = v_group_base;
                    push_vf_filter_jobs(&mut v_jobs, vf_cache, &st.best_g, &cf);
                    v_group_base += 1;
                    combo_vols.push(st.best_vol);
                    let vm3 = ((st.best_vol as i32) - 3).clamp(1, 15) as u8;
                    let vp3 = ((st.best_vol as i32) + 3).clamp(1, 15) as u8;
                    if vm3 != st.best_vol {
                        combo_vols.push(vm3);
                    }
                    if vp3 != st.best_vol && vp3 != vm3 {
                        combo_vols.push(vp3);
                    }
                    for &cv in &combo_vols {
                        v_mix_cands.push((g_cf, st.group_idx, cv, groups[st.group_idx].4));
                    }
                }
                let v_end = v_mix_cands.len();
                v_meta.push((si, v_cands, combo_f_opt, combo_vols, v_start, v_mid, v_end, st.best_f));
            }
            if !v_mix_cands.is_empty() {
                let _ts = CrossSidTraceScope::enter("polish_phase_v");
                let Some(v_losses) = try_eval_cross_sid_mix_batches_cuda(
                    &v_jobs,
                    &fixed_groups,
                    &v_mix_cands,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    use_par,
                    false,
                ) else {
                    return fallback_remaining(&states);
                };
                for (si, v_cands, combo_f_opt, combo_vols, v_start, v_mid, v_end, pre_v_f) in v_meta {
                    let st = &mut states[si];
                    for (&v, &vl) in v_cands.iter().zip(v_losses[v_start..v_mid].iter()) {
                        if vl < st.best_l {
                            st.best_l = vl;
                            st.best_vol = v;
                        }
                    }
                    if let Some(cf) = combo_f_opt {
                        for (&cv, &cl) in combo_vols.iter().zip(v_losses[v_mid..v_end].iter()) {
                            if cl < st.best_l {
                                st.best_l = cl;
                                st.best_f = cf;
                                st.best_vol = cv;
                            }
                        }
                    }
                    if st.best_f == pre_v_f {
                        st.last_vol_pol_key = Some((st.best_g, st.best_f, st.best_det.to_bits()));
                    }
                }
            }
            prune_by_rel_cap(&mut states);
            report_pct(68, &states);
        }

        // Phase G: single batched GPU launch across all active seeds
        type LockstepGenomeBatchMeta = (usize, Vec<(usize, SidGenome, f32)>, usize, usize);
        let mut g_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
        let mut g_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
        let mut g_meta: Vec<LockstepGenomeBatchMeta> = Vec::new();
        let mut g_group_base = 0usize;
        for (si, st) in states.iter().enumerate() {
            if !st.active {
                continue;
            }
            let raw_g = build_cross_sid_genome_cands(&st.best_g, st.best_det, ms, false, true, true);
            let clean = dedup_cross_sid_gd_cands(raw_g, false, true, multispeed);
            if clean.is_empty() {
                continue;
            }
            let f_opt = active_filter_opt(&st.best_f);
            let res_start = g_mix_cands.len();
            for &(_, ref cg, det) in &clean {
                for s in samples {
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        det,
                    );
                    g_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                }
                g_mix_cands.push((g_group_base, st.group_idx, st.best_vol, groups[st.group_idx].4));
                g_group_base += 1;
            }
            let res_end = g_mix_cands.len();
            g_meta.push((si, clean, res_start, res_end));
        }

        let mut g_bests: Vec<(f32, SidGenome, f32)> = states
            .iter()
            .map(|s| (s.best_l, s.best_g, s.best_det))
            .collect();
        let mut follow_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
        let mut follow_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
        let mut follow_meta: Vec<LockstepGenomeBatchMeta> = Vec::new();
        let mut follow_group_base = 0usize;

        if !g_mix_cands.is_empty() {
            let _ts = CrossSidTraceScope::enter("polish_phase_d");
            let Some(g_losses) = try_eval_cross_sid_mix_batches_cuda(
                &g_jobs,
                &fixed_groups,
                &g_mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) else {
                return fallback_remaining(&states);
            };
            for (si, clean, res_start, res_end) in g_meta {
                let st = &states[si];
                let mut axis_best: [(f32, Option<(SidGenome, f32)>); 7] = [(st.best_l, None); 7];
                let mut g_best_l = st.best_l;
                let mut g_best_g = st.best_g;
                let mut g_best_det = st.best_det;
                for ((ax, cg, det), &l) in clean.into_iter().zip(g_losses[res_start..res_end].iter()) {
                    if l < g_best_l {
                        g_best_l = l;
                        g_best_g = cg;
                        g_best_det = det;
                    }
                    if l < axis_best[ax].0 {
                        axis_best[ax] = (l, Some((cg, det)));
                    }
                }
                g_bests[si] = (g_best_l, g_best_g, g_best_det);
                let n_g_imp = axis_best.iter().filter(|x| x.1.is_some()).count();
                if n_g_imp >= 2 {
                    let raw_f = build_cross_sid_follow_cands(
                        &st.best_g,
                        st.best_det,
                        &g_best_g,
                        g_best_det,
                        &axis_best,
                        ms,
                    );
                    let clean_f = dedup_cross_sid_gd_cands(raw_f, false, true, multispeed);
                    if !clean_f.is_empty() {
                        let f_opt = active_filter_opt(&st.best_f);
                        let f_start = follow_mix_cands.len();
                        for &(_, ref cg, det) in &clean_f {
                            for s in samples {
                                let vf = renderer.build_voice_frames_ex(
                                    cg,
                                    s.midi_pitch,
                                    s.gate_sec as f64,
                                    s.velocity_dyn as f64,
                                    1,
                                    true,
                                    None,
                                    exact_sec,
                                    det,
                                );
                                follow_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                            }
                            follow_mix_cands.push((follow_group_base, st.group_idx, st.best_vol, groups[st.group_idx].4));
                            follow_group_base += 1;
                        }
                        let f_end = follow_mix_cands.len();
                        follow_meta.push((si, clean_f, f_start, f_end));
                    }
                }
            }
        }

        if !follow_mix_cands.is_empty() {
            let _ts = CrossSidTraceScope::enter("polish_phase_d");
            let Some(f_losses) = try_eval_cross_sid_mix_batches_cuda(
                &follow_jobs,
                &fixed_groups,
                &follow_mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) else {
                for (si, st) in states.iter_mut().enumerate() {
                    if !st.active {
                        continue;
                    }
                    let (gl, gg, gdet) = g_bests[si];
                    if gl < st.best_l {
                        st.best_l = gl;
                        st.best_g = gg;
                        st.best_det = gdet;
                    }
                }
                return fallback_remaining(&states);
            };
            for (si, clean_f, f_start, f_end) in follow_meta {
                for ((_, cg, det), &l) in clean_f.into_iter().zip(f_losses[f_start..f_end].iter()) {
                    if l < g_bests[si].0 {
                        g_bests[si] = (l, cg, det);
                    }
                }
            }
        }

        for (si, st) in states.iter_mut().enumerate() {
            if !st.active {
                continue;
            }
            let (gl, gg, gdet) = g_bests[si];
            if gl < st.best_l {
                st.best_l = gl;
                st.best_g = gg;
                st.best_det = gdet;
            }
            if st.best_l >= st.round_start_l - 1e-5 {
                st.active = false;
            }
        }
        prune_by_rel_cap(&mut states);
        report_pct(if round == 0 { 80 } else { 94 }, &states);
    }

    // Final batched polish_vol for only those seeds whose (g, f, det) changed since last full vol sweep
    let mut fv_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
    let mut fv_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
    let mut fv_meta: Vec<(usize, Vec<u8>, usize, usize)> = Vec::new();
    let mut fv_group_base = 0usize;
    for (si, st) in states.iter().enumerate() {
        if st.pruned {
            continue;
        }
        let cur_key = (st.best_g, st.best_f, st.best_det.to_bits());
        if st.last_vol_pol_key == Some(cur_key) {
            continue;
        }
        let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != st.best_vol).collect();
        if v_cands.is_empty() {
            continue;
        }
        let f_opt = active_filter_opt(&st.best_f);
        for s in samples {
            let vf = renderer.build_voice_frames_ex(
                &st.best_g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                1,
                true,
                None,
                exact_sec,
                st.best_det,
            );
            fv_jobs.push(build_gpu_note_job_with_filter(&vf, &st.best_g, f_opt, renderer, true, s.midi_pitch));
        }
        let v_start = fv_mix_cands.len();
        for &v in &v_cands {
            fv_mix_cands.push((fv_group_base, st.group_idx, v, groups[st.group_idx].4));
        }
        let v_end = fv_mix_cands.len();
        fv_group_base += 1;
        fv_meta.push((si, v_cands, v_start, v_end));
    }
    if !fv_mix_cands.is_empty() {
        let _ts = CrossSidTraceScope::enter("polish_vol");
        if let Some(fv_losses) = try_eval_cross_sid_mix_batches_cuda(
            &fv_jobs,
            &fixed_groups,
            &fv_mix_cands,
            samples,
            ref_feats,
            &dyns,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            false,
        ) {
            for (si, v_cands, v_start, v_end) in fv_meta {
                let st = &mut states[si];
                for (&v, &vl) in v_cands.iter().zip(fv_losses[v_start..v_end].iter()) {
                    if vl < st.best_l {
                        st.best_l = vl;
                        st.best_vol = v;
                    }
                }
            }
        } else {
            for (si, v_cands, _, _) in fv_meta {
                let st = &mut states[si];
                let (fw, fp, frp, fg, pg1, _) = groups[st.group_idx];
                let (layer_wavs, layer_peaks, layer_raw_peaks) = render_layer_wavs_with_peak(
                    &st.best_g,
                    &st.best_f,
                    st.best_det,
                    samples,
                    ref_feats,
                    renderer,
                    aa_decim,
                );
                let (vl, vv) = eval_rendered_layer_vols_ex(
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    &v_cands,
                    fw,
                    fp,
                    frp,
                    fg,
                    pg1,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer.sr,
                    false,
                    use_par,
                );
                if vl < st.best_l {
                    st.best_l = vl;
                    st.best_vol = vv;
                }
            }
        }
    }

    let mut out = vec![(f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15); n_groups];
    for mut st in states {
        let slot = &mut out[st.group_idx];
        if st.best_l < slot.0 {
            strip_ringmod_sync_bits(&mut st.best_g);
            *slot = (st.best_l, st.best_g, st.best_f, st.best_det, st.best_vol);
        }
    }
    for (gi, g) in groups.iter().enumerate() {
        if let Some((st, _, p_hi)) = g.5 {
            report_subprogress(st, p_hi, 1, 1, out[gi].0);
        }
    }
    out
}

#[allow(clippy::too_many_arguments)]
pub(super) fn polish_cross_sid_seeds_lockstep(
    top_seeds: Vec<(f32, SidGenome, FilterSpec, f32, u8)>,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    subprog: Option<(u8, u8, u8)>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    polish_cross_sid_seeds_multi_anchor_lockstep(
        &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum, primary_g1, subprog)],
        vec![top_seeds],
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    )
    .into_iter()
    .next()
    .unwrap_or((f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15))
}

pub(super) fn polish_cross_sid_layer_capped(
    cfg: CrossSidLayerPolishCfg,
    anchor: &CrossSidFixedAnchor<'_>,
    primary_g1_if_fixed: Option<&SidGenome>,
    env: &CrossSidEvalEnv<'_>,
    abort_above: Option<f32>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    let CrossSidLayerPolishCfg {
        init_g,
        init_f,
        init_detune,
        init_vol,
        init_l,
        allow_ringmod_sync,
        allow_detune,
    } = cfg;
    let CrossSidFixedAnchor {
        fixed_sum_wavs,
        fixed_peaks,
        fixed_raw_peaks,
        fixed_gain_sum,
    } = *anchor;
    let CrossSidEvalEnv {
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    } = *env;
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);
    let mut best_g = init_g;
    if !allow_ringmod_sync {
        strip_ringmod_sync_bits(&mut best_g);
    }
    let mut best_f = init_f;
    let mut best_detune = if allow_detune { init_detune } else { 0.0 };
    let mut best_vol = init_vol.clamp(1, 15);
    let mut best_l = init_l;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let polish_vol = |cur_g: &SidGenome,
                      cur_f: &FilterSpec,
                      cur_detune: f32,
                      cur_vol: &mut u8,
                      cur_l: &mut f32| {
        if samples.is_empty() {
            return;
        }
        let primary_g1 = primary_g1_if_fixed.unwrap_or(cur_g);
        if crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval())
        {
            let f_opt = active_filter_opt(cur_f);
            let mut layer_jobs = Vec::with_capacity(samples.len());
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            for s in samples {
                let vf = renderer.build_voice_frames_ex(
                    cur_g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    cur_detune,
                );
                layer_jobs.push(build_gpu_note_job_with_filter(&vf, cur_g, f_opt, renderer, true, s.midi_pitch));
            }
            let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != *cur_vol).collect();
            if !v_cands.is_empty() {
                let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = v_cands
                    .iter()
                    .map(|&v| (0usize, 0usize, v, primary_g1))
                    .collect();
                let _ts = CrossSidTraceScope::enter("polish_vol");
                if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                    &layer_jobs,
                    &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                    &mix_cands,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    use_par,
                    false,
                ) {
                    for (&v, vl) in v_cands.iter().zip(losses) {
                        if vl < *cur_l {
                            *cur_l = vl;
                            *cur_vol = v;
                        }
                    }
                    return;
                }
            }
        }
        let (layer_wavs, layer_peaks, layer_raw_peaks) =
            render_layer_wavs_with_peak(cur_g, cur_f, cur_detune, samples, ref_feats, renderer, aa_decim);
        if use_par {
            let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != *cur_vol).collect();
            if !v_cands.is_empty() {
                let (vl, vv) = eval_rendered_layer_vols_ex(
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    &v_cands,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer.sr,
                    false,
                    use_par,
                );
                if vl < *cur_l {
                    *cur_l = vl;
                    *cur_vol = vv;
                }
            }
        } else {
            for step in [4i32, 2, 1] {
                let mut v_cands = Vec::with_capacity(4);
                for &k in &[2i32, 1, -1, -2] {
                    let v = ((*cur_vol as i32) + k * step).clamp(1, 15) as u8;
                    if v != *cur_vol && !v_cands.contains(&v) {
                        v_cands.push(v);
                    }
                }
                if v_cands.is_empty() {
                    continue;
                }
                let (vl, vv) = eval_rendered_layer_vols_ex(
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    &v_cands,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer.sr,
                    false,
                    false,
                );
                if vl < *cur_l {
                    *cur_l = vl;
                    *cur_vol = vv;
                }
            }
        }
    };

    let eval_f_cands = |f_cands: Vec<FilterSpec>,
                        cur_g: &SidGenome,
                        cur_detune: f32,
                        cur_vol: u8,
                        cur_f: &mut FilterSpec,
                        cur_l: &mut f32| {
        // Deduplicate inactive filter specs (filt_enabled == 0 or filt_voice_mask == 0)
        let mut seen_inactive = false;
        let f_cands: Vec<FilterSpec> = f_cands
            .into_iter()
            .filter(|f| {
                if f.filt_enabled == 0 || (f.filt_voice_mask & 0x07) == 0 {
                    if seen_inactive {
                        return false;
                    }
                    seen_inactive = true;
                }
                true
            })
            .collect();
        if f_cands.is_empty() {
            return;
        }
        let losses = eval_filter_list_against_fixed(
            cur_g,
            cur_detune,
            cur_vol,
            &f_cands,
            fixed_sum_wavs,
            fixed_peaks,
            fixed_raw_peaks,
            fixed_gain_sum,
            primary_g1_if_fixed,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            opts.max_inner_threads,
        );
        for (fl, fspec) in losses.into_iter().zip(f_cands) {
            if fl < *cur_l {
                *cur_l = fl;
                *cur_f = fspec;
            }
        }
    };

    let eval_g_cands = |mut g_cands: Vec<SidGenome>,
                        cur_f: &FilterSpec,
                        cur_detune: f32,
                        cur_vol: u8,
                        cur_g: &mut SidGenome,
                        cur_l: &mut f32| {
        if g_cands.is_empty() {
            return;
        }
        if !allow_ringmod_sync {
            for cg in &mut g_cands {
                strip_ringmod_sync_bits(cg);
            }
        }
        let n_s = samples.len();
        let total_jobs = g_cands.len().saturating_mul(n_s);
        let f_opt = active_filter_opt(cur_f);
        let gpu_losses: Option<Vec<f32>> = if n_s > 0
            && crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_jobs))
        {
            let mut flat_jobs = Vec::with_capacity(total_jobs);
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            for cg in &g_cands {
                for s in samples {
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        cur_detune,
                    );
                    flat_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                }
            }
            let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = g_cands
                .iter()
                .enumerate()
                .map(|(g_idx, cg)| (g_idx, 0usize, cur_vol, primary_g1_if_fixed.unwrap_or(cg)))
                .collect();
            let _ts = CrossSidTraceScope::enter("eval_g_cands");
            if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                &flat_jobs,
                &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) {
                Some(losses)
            } else {
                let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
                    flat_jobs.into_iter().enumerate().collect();
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim).map(|(wavs, eps, raw_pks)| {
                    let ms_val = ms_u8(multispeed);
                    let score_g = |g_idx: usize| -> f32 {
                        let base = g_idx * n_s;
                        let mut cand_feats = Vec::with_capacity(n_s);
                        for (i, s) in samples.iter().enumerate() {
                            let (mix, mix_peak) = mix_fixed_and_layer_vol_with_peak(
                                &fixed_sum_wavs[i],
                                fixed_gain_sum,
                                &wavs[base + i],
                                cur_vol,
                            );
                            let raw_peak = combine_mix_raw_peak(
                                mix_peak,
                                fixed_raw_peaks.get(i).copied().unwrap_or(0.0),
                                fixed_gain_sum,
                                raw_pks[base + i],
                                cur_vol,
                            );
                            let ep_max = fixed_peaks[i].max(eps[base + i]);
                            cand_feats.push(compute_audio_features_with_peak(
                                &mix,
                                renderer.sr,
                                s.midi_pitch,
                                Some(s.gate_sec as f64),
                                ep_max,
                                Some(raw_peak),
                                RESID_PATCH_FLAG_IS_REF,
                            ));
                        }
                        let primary_g1 = primary_g1_if_fixed.unwrap_or(&g_cands[g_idx]);
                        compute_patch_loss_ms(ref_feats, &cand_feats, primary_g1, &dyns, brightness, ms_val)
                    };
                    if use_par {
                        (0..g_cands.len()).into_par_iter().map(score_g).collect()
                    } else {
                        (0..g_cands.len()).map(score_g).collect()
                    }
                })
            }
        } else {
            None
        };

        let losses: Vec<f32> = if let Some(gl) = gpu_losses {
            gl
        } else {
            let run_one = |cg: &SidGenome| {
                eval_layer_against_fixed(
                    cg,
                    cur_f,
                    cur_detune,
                    cur_vol,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            if use_par {
                g_cands.par_iter().map(run_one).collect()
            } else {
                g_cands.iter().map(run_one).collect()
            }
        };
        for (gl, gcand) in losses.into_iter().zip(g_cands) {
            if gl < *cur_l {
                *cur_l = gl;
                *cur_g = gcand;
            }
        }
    };

    let coalesce_cuda = !samples.is_empty()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval());

    if coalesce_cuda {
        let n_s = samples.len();
        let active_mask = (1u8 << (best_g.role_ch & 0x07)) | best_f.filt_voice_mask | 0x07;

        let eval_gd_batch = |cands_in: Vec<(usize, SidGenome, f32)>,
                             cur_f: &FilterSpec,
                             cur_vol: u8|
         -> Option<Vec<(usize, SidGenome, f32, f32)>> {
            if cands_in.is_empty() {
                return Some(Vec::new());
            }
            let f_opt = active_filter_opt(cur_f);
            let clean = dedup_cross_sid_gd_cands(cands_in, allow_ringmod_sync, allow_detune, multispeed);
            if clean.is_empty() {
                return Some(Vec::new());
            }
            let mut flat_jobs = Vec::with_capacity(clean.len() * n_s);
            let mut mix_cands = Vec::with_capacity(clean.len());
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            for (c_idx, &(_, ref cg, det)) in clean.iter().enumerate() {
                for s in samples {
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        det,
                    );
                    flat_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                }
                mix_cands.push((c_idx, 0usize, cur_vol, primary_g1_if_fixed.unwrap_or(cg)));
            }
            let _ts = CrossSidTraceScope::enter("polish_phase_d");
            let losses = try_eval_cross_sid_mix_batches_cuda(
                &flat_jobs,
                &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            )?;
            Some(
                clean
                    .into_iter()
                    .zip(losses)
                    .map(|((ax, cg, det), l)| (ax, cg, det, l))
                    .collect(),
            )
        };

        let mut fast_gpu_ok = true;
        let mut last_vol_pol_key: Option<(SidGenome, FilterSpec, u32)> = None;
        for round in 0..2 {
            let round_start_l = best_l;

            // Phase F: Coalesce filter_seeds + cutoff + res + env into 1 GPU batch
            let f_tagged = build_cross_sid_filter_cands(&best_f, active_mask);
            if !f_tagged.is_empty() {
                let f_cands: Vec<FilterSpec> = f_tagged.iter().map(|&(_, f)| f).collect();
                let f_losses = eval_filter_list_against_fixed(
                    &best_g,
                    best_detune,
                    best_vol,
                    &f_cands,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    opts.max_inner_threads,
                );
                let mut axis_f: [(f32, Option<FilterSpec>); 4] = [(best_l, None); 4];
                let mut f_best_l = best_l;
                let mut f_best = best_f;
                for (&(ax, fs), fl) in f_tagged.iter().zip(f_losses) {
                    if fl < f_best_l {
                        f_best_l = fl;
                        f_best = fs;
                    }
                    if fl < axis_f[ax].0 {
                        axis_f[ax] = (fl, Some(fs));
                    }
                }
                let mut pending_combo_f: Option<FilterSpec> = None;
                if f_best.filt_enabled != 0 && best_f.filt_enabled != 0 {
                    let n_f_imp = (1..=3).filter(|&ax| axis_f[ax].1.is_some()).count();
                    if n_f_imp >= 2 {
                        let mut combo_f = best_f;
                        if let Some(fc) = axis_f[1].1 {
                            combo_f.filt_cutoff = fc.filt_cutoff;
                        }
                        if let Some(fr) = axis_f[2].1 {
                            combo_f.filt_res = fr.filt_res;
                        }
                        if let Some(fe) = axis_f[3].1 {
                            combo_f.filt_env_start = fe.filt_env_start;
                            combo_f.filt_env_ticks = fe.filt_env_ticks;
                            combo_f.filt_env_step = fe.filt_env_step;
                        }
                        if combo_f != f_best && combo_f != best_f {
                            pending_combo_f = Some(combo_f);
                        }
                    }
                }
                if f_best_l < best_l {
                    best_l = f_best_l;
                    best_f = f_best;
                }
                if round == 0 {
                    // Combine optional `combo_f` check into the same GPU batch as `polish_vol`
                    // (eliminating the standalone 1-candidate `items=3` launch).
                    let primary_g1 = primary_g1_if_fixed.unwrap_or(&best_g);
                    let f_opt_best = active_filter_opt(&best_f);
                    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                    let mut batch_jobs = Vec::with_capacity(if pending_combo_f.is_some() { 2 * n_s } else { n_s });
                    let build_vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
                        .iter()
                        .map(|s| {
                            renderer.build_voice_frames_ex(
                                &best_g,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                None,
                                exact_sec,
                                best_detune,
                            )
                        })
                        .collect();
                    for s_idx in 0..n_s {
                        batch_jobs.push(build_gpu_note_job_with_filter(
                            &build_vf_cache[s_idx],
                            &best_g,
                            f_opt_best,
                            renderer,
                            true,
                            samples[s_idx].midi_pitch,
                        ));
                    }
                    let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != best_vol).collect();
                    let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = v_cands
                        .iter()
                        .map(|&v| (0usize, 0usize, v, primary_g1))
                        .collect();
                    let mut combo_vols: Vec<u8> = Vec::new();
                    if let Some(cf) = pending_combo_f {
                        let f_opt_cf = active_filter_opt(&cf);
                        for s_idx in 0..n_s {
                            batch_jobs.push(build_gpu_note_job_with_filter(
                                &build_vf_cache[s_idx],
                                &best_g,
                                f_opt_cf,
                                renderer,
                                true,
                                samples[s_idx].midi_pitch,
                            ));
                        }
                        combo_vols.push(best_vol);
                        let vm3 = ((best_vol as i32) - 3).clamp(1, 15) as u8;
                        let vp3 = ((best_vol as i32) + 3).clamp(1, 15) as u8;
                        if vm3 != best_vol {
                            combo_vols.push(vm3);
                        }
                        if vp3 != best_vol && vp3 != vm3 {
                            combo_vols.push(vp3);
                        }
                        for &cv in &combo_vols {
                            mix_cands.push((1usize, 0usize, cv, primary_g1));
                        }
                    }
                    if !mix_cands.is_empty() {
                        let pre_v_f = best_f;
                        let _ts = CrossSidTraceScope::enter("polish_phase_v");
                        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                            &batch_jobs,
                            &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                            &mix_cands,
                            samples,
                            ref_feats,
                            &dyns,
                            multispeed,
                            brightness,
                            renderer,
                            aa_decim,
                            use_par,
                            false,
                        ) {
                            let n_v = v_cands.len();
                            for (&v, &vl) in v_cands.iter().zip(losses[..n_v].iter()) {
                                if vl < best_l {
                                    best_l = vl;
                                    best_vol = v;
                                }
                            }
                            if let Some(cf) = pending_combo_f {
                                for (&cv, &cl) in combo_vols.iter().zip(losses[n_v..].iter()) {
                                    if cl < best_l {
                                        best_l = cl;
                                        best_f = cf;
                                        best_vol = cv;
                                    }
                                }
                            }
                            if best_f == pre_v_f {
                                last_vol_pol_key = Some((best_g, best_f, best_detune.to_bits()));
                            }
                        } else {
                            polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
                            last_vol_pol_key = Some((best_g, best_f, best_detune.to_bits()));
                        }
                    }
                    if let Some(cap) = abort_above {
                        if best_l > cap {
                            return (best_l, best_g, best_f, best_detune, best_vol);
                        }
                    }
                }
            } else if round == 0 {
                polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
                last_vol_pol_key = Some((best_g, best_f, best_detune.to_bits()));
                if let Some(cap) = abort_above {
                    if best_l > cap {
                        return (best_l, best_g, best_f, best_detune, best_vol);
                    }
                }
            }

            // Phase G: Coalesce AD/D/S + R + PW + LFO + Wave + Detune + Delay into 1 GPU batch
            let g_cands = build_cross_sid_genome_cands(&best_g, best_detune, ms, allow_ringmod_sync, allow_detune, primary_g1_if_fixed.is_some());

            let Some(g_results) = eval_gd_batch(g_cands, &best_f, best_vol) else {
                fast_gpu_ok = false;
                break;
            };
            let mut axis_best: [(f32, Option<(SidGenome, f32)>); 7] = [(best_l, None); 7];
            let mut g_best_l = best_l;
            let mut g_best_g = best_g;
            let mut g_best_det = best_detune;
            for (ax, cg, det, l) in g_results {
                if l < g_best_l {
                    g_best_l = l;
                    g_best_g = cg;
                    g_best_det = det;
                }
                if l < axis_best[ax].0 {
                    axis_best[ax] = (l, Some((cg, det)));
                }
            }

            // Greedy non-conflicting multi-axis merge across improved axes
            let n_g_imp = axis_best.iter().filter(|x| x.1.is_some()).count();
            if n_g_imp >= 2 {
                let follow_cands = build_cross_sid_follow_cands(&best_g, best_detune, &g_best_g, g_best_det, &axis_best, ms);
                if !follow_cands.is_empty() {
                    if let Some(f_res) = eval_gd_batch(follow_cands, &best_f, best_vol) {
                        for (_, cg, det, l) in f_res {
                            if l < g_best_l {
                                g_best_l = l;
                                g_best_g = cg;
                                g_best_det = det;
                            }
                        }
                    }
                }
            }
            if g_best_l < best_l {
                best_l = g_best_l;
                best_g = g_best_g;
                best_detune = g_best_det;
            }
            if best_l >= round_start_l - 1e-5 {
                break;
            }
        }
        if fast_gpu_ok {
            let cur_vol_key = (best_g, best_f, best_detune.to_bits());
            if last_vol_pol_key != Some(cur_vol_key) {
                polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
            }
            if !allow_ringmod_sync {
                strip_ringmod_sync_bits(&mut best_g);
            }
            return (best_l, best_g, best_f, best_detune, best_vol);
        }
    }

    // 1. Filter mode / enabled / cutoff / resonance / envelope (shared builders -> eval_f_cands)
    let active_mask = (1u8 << (best_g.role_ch & 0x07)) | best_f.filt_voice_mask | 0x07;
    let mut filter_seeds: Vec<FilterSpec> = Vec::new();
    push_cross_sid_filter_mode_cands(&best_f, active_mask, &mut |_, f| filter_seeds.push(f));
    eval_f_cands(filter_seeds, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);

    let polish_filter_cutoff_res_env =
        |cur_g: &SidGenome,
         cur_detune: f32,
         cur_vol: u8,
         cur_f: &mut FilterSpec,
         cur_l: &mut f32,
         cut_deltas_batched: &[i32],
         cut_steps_seq: &[i32],
         include_env: bool| {
            if cur_f.filt_enabled == 0 {
                return;
            }
            if coalesce_cuda {
                let mut cut_res_cands = Vec::with_capacity(cut_deltas_batched.len() + 16);
                push_cross_sid_cutoff_cands(cur_f, cut_deltas_batched, &mut |_, f| {
                    cut_res_cands.push(f);
                });
                push_cross_sid_res_cands(cur_f, true, &mut |_, f| cut_res_cands.push(f));
                eval_f_cands(cut_res_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            } else {
                for &step in cut_steps_seq {
                    let mut cut_cands = Vec::with_capacity(4);
                    let deltas = [-2 * step, -step, step, 2 * step];
                    push_cross_sid_cutoff_cands(cur_f, &deltas, &mut |_, f| cut_cands.push(f));
                    eval_f_cands(cut_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
                }
                let mut res_cands = Vec::with_capacity(16);
                push_cross_sid_res_cands(cur_f, false, &mut |_, f| res_cands.push(f));
                eval_f_cands(res_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            }

            if include_env {
                let mut env_cands = Vec::new();
                let extra = if coalesce_cuda {
                    &[-6i32, -3, -2, 2, 3, 6][..]
                } else {
                    &[][..]
                };
                push_cross_sid_filter_env_cands(cur_f, extra, &mut |_, f| env_cands.push(f));
                eval_f_cands(env_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            }
        };

    polish_filter_cutoff_res_env(
        &best_g,
        best_detune,
        best_vol,
        &mut best_f,
        &mut best_l,
        &[-32, -24, -16, -12, -8, -4, -2, 2, 4, 8, 12, 16, 24, 32],
        &[16, 8, 4, 2],
        true,
    );
    polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);

    if let Some(cap) = abort_above {
        if best_l > cap {
            return (best_l, best_g, best_f, best_detune, best_vol);
        }
    }

    // 2. ADSR A / D / S / R (shared builders -> eval_g_cands)
    let mut ad_cands = Vec::new();
    push_cross_sid_ad_s_cands(&best_g, ms, &mut |_, c| ad_cands.push(c));
    eval_g_cands(ad_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);

    let mut r_cands = Vec::new();
    push_cross_sid_r_cands(&best_g, ms, &mut |_, c| r_cands.push(c));
    eval_g_cands(r_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);

    // 3. Pulse width + LFO modulation
    if genome_uses_pulse(&best_g) {
        for step in [96i32, 32, 8] {
            let mut pw_cands = Vec::with_capacity(4);
            let deltas = [-2 * step, -step, step, 2 * step];
            push_cross_sid_pw_cands(&best_g, &deltas, &mut |_, c| pw_cands.push(c));
            eval_g_cands(pw_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
        }
        let mut lfo_cands = Vec::with_capacity(4);
        push_cross_sid_lfo_cands(&best_g, &mut |_, c| lfo_cands.push(c));
        eval_g_cands(lfo_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
    }

    // 4. Waveform / note-offset
    let mut wf_cands = Vec::new();
    push_cross_sid_wave_cands(&best_g, ms, allow_ringmod_sync, &mut |_, c| wf_cands.push(c));
    eval_g_cands(wf_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);

    // 4b. Per-layer detune cents polish (±12 cents)
    if allow_detune {
        let detune_grid = [-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0];
        let detune_cands: Vec<f32> = detune_grid
            .iter()
            .copied()
            .filter(|&d| (d - best_detune).abs() > 1e-3)
            .collect();
        if !detune_cands.is_empty() {
            let run_one = |&d: &f32| {
                eval_layer_against_fixed(
                    &best_g,
                    &best_f,
                    d,
                    best_vol,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            let losses: Vec<f32> = if use_par {
                detune_cands.par_iter().map(run_one).collect()
            } else {
                detune_cands.iter().map(run_one).collect()
            };
            for (dl, d) in losses.into_iter().zip(detune_cands) {
                if dl < best_l {
                    best_l = dl;
                    best_detune = d;
                }
            }
        }
    }

    // 4c. Signal-driven Layer Start Delay (1..=3 fine flams + signal secondary attacks up to 49 frames)
    if let Some(primary_g1) = primary_g1_if_fixed {
        let prev_l = best_l;
        let signal_delays = detect_signal_delay_frames_from_features(ref_feats, multispeed);
        let delay_cands: Vec<SidGenome> = signal_delays
            .into_iter()
            .map(|d| with_silent_delay(&best_g, d))
            .collect();
        eval_g_cands(delay_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
        if best_l < prev_l {
            // Re-polish ADSR & vol against delayed onset
            let base_a = (best_g.ad >> 4) & 0x0F;
            let base_d = best_g.ad & 0x0F;
            let mut d_cands = Vec::with_capacity(6);
            for dd in [-2i32, -1, 1, 2] {
                let mut cg = best_g;
                cg.ad = (base_a << 4) | (((base_d as i32) + dd).clamp(0, 15) as u8);
                enforce_nohr_noise_invariant(&mut cg, ms);
                clamp_cmd_setsr_invariant(&mut cg);
                d_cands.push(cg);
            }
            eval_g_cands(d_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
            let (d_wavs, d_peaks, d_raw_peaks) =
                render_layer_wavs_with_peak(&best_g, &best_f, best_detune, samples, ref_feats, renderer, aa_decim);
            let (vl, vv) = eval_rendered_layer_vols(
                &d_wavs,
                &d_peaks,
                &d_raw_peaks,
                &[4u8, 6, 8, 10, 12, 14, 15],
                fixed_sum_wavs,
                fixed_peaks,
                fixed_raw_peaks,
                fixed_gain_sum,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer.sr,
                false,
            );
            if vl < best_l {
                best_l = vl;
                best_vol = vv;
            }
        }
    }

    // 4d. 4-bit $D418 volume polish across 1..=15 (reusing single y_layer render!)
    polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);

    // 5. Re-align filter cutoff & resonance after ADSR/PW/Wave/Detune/Vol polish
    if best_f.filt_enabled != 0 {
        polish_filter_cutoff_res_env(
            &best_g,
            best_detune,
            best_vol,
            &mut best_f,
            &mut best_l,
            &[-16, -12, -8, -4, -2, 2, 4, 8, 12, 16],
            &[8, 4, 2],
            false,
        );
        polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
    }

    if !allow_ringmod_sync {
        strip_ringmod_sync_bits(&mut best_g);
    }

    (best_l, best_g, best_f, best_detune, best_vol)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn polish_joint_layers_vol_cutoff_res<const K: usize>(
    init_layers: [CrossSidLayerSpec; K],
    init_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    sub_stage: u8,
) -> (f32, [CrossSidLayerSpec; K]) {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let mut layers = init_layers;
    let mut cur_loss = init_loss;

    let use_par = should_use_rayon(opts.max_inner_threads);
    let n_s = samples.len();
    let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_raw_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    let init_cuda = if n_s > 0
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_gpu_feature_extraction() || c.has_cross_sid_mix_gpu())
    {
        let mut jobs = Vec::with_capacity(K * n_s);
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        for (k, layer) in layers.iter().enumerate() {
            let f_opt = active_filter_opt(&layer.filter);
            for (s_idx, s) in samples.iter().enumerate() {
                let vf = renderer.build_voice_frames_ex(
                    &layer.genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    layer.detune_cents,
                );
                jobs.push((
                    k * n_s + s_idx,
                    build_gpu_note_job_with_filter(&vf, &layer.genome, f_opt, renderer, true, s.midi_pitch),
                ));
            }
        }
        try_render_note_jobs_cuda(jobs, renderer, aa_decim)
    } else {
        None
    };
    if let Some((all_w, all_p, all_rp)) = init_cuda {
        for k in 0..K {
            let base = k * n_s;
            layer_wavs[k] = all_w[base..base + n_s].to_vec();
            layer_peaks[k] = all_p[base..base + n_s].to_vec();
            layer_raw_peaks[k] = all_rp[base..base + n_s].to_vec();
        }
    } else {
        for k in 0..K {
            let (w, p, rp) = render_layer_wavs_with_peak(
                &layers[k].genome,
                &layers[k].filter,
                layers[k].detune_cents,
                samples,
                ref_feats,
                renderer,
                aa_decim,
            );
            layer_wavs[k] = w;
            layer_peaks[k] = p;
            layer_raw_peaks[k] = rp;
        }
    }

    for k in 0..K {
        let pol_pct = (91 + (k * 8) / K.max(1)).min(98) as u8;
        report_subprogress(sub_stage, pol_pct, 1, 1, cur_loss);
        let mut fixed_sum = vec![vec![0.0f32; samples.first().map_or(0, |_| layer_wavs[0][0].len())]; samples.len()];
        let mut fixed_peaks = vec![0.0f32; samples.len()];
        let mut fixed_raw_peaks = vec![0.0f32; samples.len()];
        let mut fixed_gain = 0.0f32;
        for (i, _s) in samples.iter().enumerate() {
            let mut min_l = usize::MAX;
            for j in 0..K {
                if j != k {
                    min_l = min_l.min(layer_wavs[j][i].len());
                    fixed_peaks[i] = fixed_peaks[i].max(layer_peaks[j][i]);
                }
            }
            if min_l == usize::MAX {
                min_l = 0;
            }
            fixed_sum[i].resize(min_l, 0.0);
        }
        for j in 0..K {
            if j == k {
                continue;
            }
            let gj = layer_vol_to_gain(layers[j].vol);
            fixed_gain += gj;
            for i in 0..samples.len() {
                let rj = layer_raw_peaks[j][i];
                if rj > 1.0 {
                    fixed_raw_peaks[i] = fixed_raw_peaks[i].max(rj * gj);
                }
                let n = fixed_sum[i].len();
                for t in 0..n {
                    fixed_sum[i][t] += gj * layer_wavs[j][i][t];
                }
            }
        }

        // Quick GPU-coalesced cutoff + resonance polish on chip k in 1 batch
        let mut pending_combo_f: Option<FilterSpec> = None;
        if layers[k].filter.filt_enabled != 0 {
            let orig_f = layers[k].filter;
            let primary_opt = if k == 0 { None } else { Some(&layers[0].genome) };
            let mut f_tagged: Vec<(u8, FilterSpec)> = Vec::with_capacity(32);
            let mut seen_f: HashSet<Option<FilterCacheKey>> = HashSet::new();
            for &dc in &[-32i32, -24, -16, -12, -8, -6, -4, -2, 2, 4, 6, 8, 12, 16, 24, 32] {
                let mut f = orig_f;
                f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF4) as u8;
                if seen_f.insert(filter_cache_key(&f)) {
                    f_tagged.push((0, f));
                }
            }
            let kt = orig_f.filt_res & 0xF0;
            for r in 0u8..=15u8 {
                let cand_res = kt | (r & 0x0F);
                if cand_res != orig_f.filt_res {
                    let mut f = orig_f;
                    f.filt_res = cand_res;
                    if seen_f.insert(filter_cache_key(&f)) {
                        f_tagged.push((1, f));
                    }
                }
            }
            if !f_tagged.is_empty() {
                let f_cands: Vec<FilterSpec> = f_tagged.iter().map(|&(_, f)| f).collect();
                let losses = eval_filter_list_against_fixed(
                    &layers[k].genome,
                    layers[k].detune_cents,
                    layers[k].vol,
                    &f_cands,
                    &fixed_sum,
                    &fixed_peaks,
                    &fixed_raw_peaks,
                    fixed_gain,
                    primary_opt,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    opts.max_inner_threads,
                );
                let mut best_cut: Option<(f32, u8)> = None;
                let mut best_res: Option<(f32, u8)> = None;
                for (&(ax, fspec), fl) in f_tagged.iter().zip(losses) {
                    if fl < cur_loss {
                        cur_loss = fl;
                        layers[k].filter = fspec;
                    }
                    if ax == 0 && best_cut.is_none_or(|(bl, _)| fl < bl) {
                        best_cut = Some((fl, fspec.filt_cutoff));
                    } else if ax == 1 && best_res.is_none_or(|(bl, _)| fl < bl) {
                        best_res = Some((fl, fspec.filt_res));
                    }
                }
                if let (Some((cl, c_val)), Some((rl, r_val))) = (best_cut, best_res) {
                    if cl < cur_loss + 0.01 && rl < cur_loss + 0.01 {
                        let mut combo_f = orig_f;
                        combo_f.filt_cutoff = c_val;
                        combo_f.filt_res = r_val;
                        if combo_f != layers[k].filter && combo_f != orig_f {
                            pending_combo_f = Some(combo_f);
                        }
                    }
                }
            }
        }

        // Exact 1..=15 $D418 volume polish (+ optional `combo_f` combined in 1 GPU batch)
        let primary_g1 = &layers[0].genome;
        let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != layers[k].vol).collect();
        let mut gpu_vol_done = false;
        let filter_pre_vol = layers[k].filter;
        if (!v_cands.is_empty() || pending_combo_f.is_some())
            && !samples.is_empty()
            && crate::cuda_backend::global_cuda_engine()
                .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval())
        {
            let f_opt = active_filter_opt(&filter_pre_vol);
            let mut layer_jobs = Vec::with_capacity(if pending_combo_f.is_some() { 2 * n_s } else { n_s });
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames_ex(
                        &layers[k].genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        layers[k].detune_cents,
                    )
                })
                .collect();
            for s_idx in 0..n_s {
                layer_jobs.push(build_gpu_note_job_with_filter(
                    &vf_cache[s_idx],
                    &layers[k].genome,
                    f_opt,
                    renderer,
                    true,
                    samples[s_idx].midi_pitch,
                ));
            }
            let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = v_cands
                .iter()
                .map(|&v| (0usize, 0usize, v, primary_g1))
                .collect();
            let mut combo_vols = Vec::new();
            if let Some(cf) = pending_combo_f {
                let f_opt_cf = active_filter_opt(&cf);
                for s_idx in 0..n_s {
                    layer_jobs.push(build_gpu_note_job_with_filter(
                        &vf_cache[s_idx],
                        &layers[k].genome,
                        f_opt_cf,
                        renderer,
                        true,
                        samples[s_idx].midi_pitch,
                    ));
                }
                let cur_v = layers[k].vol;
                combo_vols.push(cur_v);
                let vm3 = ((cur_v as i32) - 3).clamp(1, 15) as u8;
                let vp3 = ((cur_v as i32) + 3).clamp(1, 15) as u8;
                if vm3 != cur_v {
                    combo_vols.push(vm3);
                }
                if vp3 != cur_v && vp3 != vm3 {
                    combo_vols.push(vp3);
                }
                for &cv in &combo_vols {
                    mix_cands.push((1usize, 0usize, cv, primary_g1));
                }
            }
            let _ts = CrossSidTraceScope::enter("polish_joint");
            if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                &layer_jobs,
                &[(&fixed_sum, &fixed_peaks, &fixed_raw_peaks, fixed_gain)],
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) {
                let n_v = v_cands.len();
                for (&v, &vl) in v_cands.iter().zip(losses[..n_v].iter()) {
                    if vl < cur_loss {
                        cur_loss = vl;
                        layers[k].vol = v;
                    }
                }
                if let Some(cf) = pending_combo_f {
                    for (&cv, &cl) in combo_vols.iter().zip(losses[n_v..].iter()) {
                        if cl < cur_loss {
                            cur_loss = cl;
                            layers[k].filter = cf;
                            layers[k].vol = cv;
                        }
                    }
                }
                gpu_vol_done = true;
            }
        }
        if layers[k].filter != init_layers[k].filter && (!gpu_vol_done || k + 1 < K) {
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            let f_opt = active_filter_opt(&layers[k].filter);
            let jobs: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = samples
                .iter()
                .enumerate()
                .map(|(s_idx, s)| {
                    let vf = renderer.build_voice_frames_ex(
                        &layers[k].genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        layers[k].detune_cents,
                    );
                    (
                        s_idx,
                        build_gpu_note_job_with_filter(&vf, &layers[k].genome, f_opt, renderer, true, s.midi_pitch),
                    )
                })
                .collect();
            if let Some((nw, np, nrp)) = try_render_note_jobs_cuda(jobs, renderer, aa_decim) {
                layer_wavs[k] = nw;
                layer_peaks[k] = np;
                layer_raw_peaks[k] = nrp;
            } else {
                let (nw, np, nrp) = render_layer_wavs_with_peak(
                    &layers[k].genome,
                    &layers[k].filter,
                    layers[k].detune_cents,
                    samples,
                    ref_feats,
                    renderer,
                    aa_decim,
                );
                layer_wavs[k] = nw;
                layer_peaks[k] = np;
                layer_raw_peaks[k] = nrp;
            }
        }
        if !gpu_vol_done && !v_cands.is_empty() {
            let (vl, vv) = eval_rendered_layer_vols_ex(
                &layer_wavs[k],
                &layer_peaks[k],
                &layer_raw_peaks[k],
                &v_cands,
                &fixed_sum,
                &fixed_peaks,
                &fixed_raw_peaks,
                fixed_gain,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer.sr,
                false,
                use_par,
            );
            if vl < cur_loss {
                cur_loss = vl;
                layers[k].vol = vv;
            }
        }
        if k > 0 {
            strip_ringmod_sync_bits(&mut layers[k].genome);
        }
    }

    report_subprogress(sub_stage, 99, 1, 1, cur_loss);
    (cur_loss, layers)
}

#[cfg(test)]
mod multi_row_wt_tests {
    use super::*;

    #[test]
    fn secondary_cross_sid_emits_and_mutates_multi_row_wt_preserving_delay_and_no_mod() {
        let mut g_single = SidGenome {
            ad: 0x08,
            sr: 0xA6,
            firstwave: 0x09,
            wt_len: 1,
            wt_loop: -1,
            ..Default::default()
        };
        g_single.wt_wave[0] = 0x41;
        g_single.wt_note[0] = 0x00;

        let mut single_cands = Vec::new();
        push_cross_sid_wave_cands(&g_single, 1, false, &mut |_, c| single_cands.push(c));
        assert!(
            single_cands.iter().any(|c| c.wt_len >= 2),
            "1-row secondary Cross-SID layer must propose multi-row WT evolutions"
        );
        for c in &single_cands {
            for &wb in &c.wt_wave[..(c.wt_len as usize).min(16)] {
                if (0x10..0xF0).contains(&wb) {
                    assert_eq!(wb & 0x06, 0, "secondary Cross-SID WT must stay RM/Sync-free");
                }
            }
        }

        // Leading silent delay row must stay intact when polishing multi-row WT
        let mut g_delayed = SidGenome {
            ad: 0x08,
            sr: 0xA6,
            firstwave: 0xFF,
            ..Default::default()
        };
        set_wt_rows_with_loop(
            &mut g_delayed,
            &[(0x02, 0x80), (0x41, 0x00), (0x02, 0x80), (0xF6, 0x28)],
            -1,
        );
        let mut delayed_cands = Vec::new();
        push_cross_sid_wave_cands(&g_delayed, 1, false, &mut |_, c| delayed_cands.push(c));
        assert!(!delayed_cands.is_empty(), "multi-row delayed secondary layer must produce candidates");
        assert!(
            delayed_cands.iter().all(|c| c.wt_wave[0] == 0x02 && c.wt_note[0] == 0x80),
            "leading silent delay row must be preserved during multi-row WT polish"
        );
        assert!(
            delayed_cands.iter().any(|c| c.wt_len == 4 && c.wt_wave[1] != 0x41),
            "multi-row polish must mutate active waveform rows in place"
        );
        assert!(
            delayed_cands.iter().any(|c| c.wt_len == 2 && c.wt_wave[1] == 0x41),
            "multi-row polish must allow collapsing back to delayed single row"
        );
    }
}
