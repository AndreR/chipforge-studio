use super::*;

#[allow(clippy::too_many_arguments)]
fn optimize_drum_patch_internal(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    enable_filter_cotune: bool,
) -> (SidGenome, FilterSpec, f32, f32) {
    let (_dry_g, _dry_l, best_g, best_f, init_loss, best_loss) = optimize_drum_patch_core(
        ref_wav,
        sample,
        seed_genome,
        iterations,
        task_seed,
        sample_rate,
        is_6581,
        multispeed,
        enable_filter_cotune,
        None,
    );
    (best_g, best_f, init_loss, best_loss)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn optimize_drum_patch_core(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    enable_filter_cotune: bool,
    precomputed_ref_feat: Option<&DrumAudioFeatures>,
) -> (SidGenome, f32, SidGenome, FilterSpec, f32, f32) {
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
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 1.50);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);

    let init_loss = eval_drum_dual_gate(
        seed_genome,
        None,
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
    );

    let (gt_hr_init, _) = compute_physical_gatetimers(ms);
    let (analytical_seeds, analytical_filters) =
        analyze_drum_reference_seeds(ref_wav, sr, eff_pitch, is_6581, ms, gt_hr_init);
    let (mut coarse_cands, rm_probe_start) = build_drum_candidate_genomes_with_probe(eff_pitch, ms);
    let rm_probe_end = coarse_cands.len();
    coarse_cands.extend(analytical_seeds.iter().copied());
    let mut sanitized_seed = *seed_genome;
    sanitized_seed.ad &= 0x0F;
    sanitize_drum_genome(&mut sanitized_seed, eff_pitch, ms);
    coarse_cands.push(sanitized_seed);

    report_subprogress(SUBSTAGE_COARSE_SWEEP, 10, 1, 1, init_loss);
    let mut coarse_losses = eval_drum_cands(
        &coarse_cands,
        None,
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        use_par,
    );

    let mut best_arch_loss = f32::INFINITY;
    let mut best_rm_probe_loss = f32::INFINITY;
    for (idx, &lv) in coarse_losses.iter().enumerate() {
        if idx >= rm_probe_start && idx < rm_probe_end {
            if lv < best_rm_probe_loss {
                best_rm_probe_loss = lv;
            }
        } else if lv < best_arch_loss {
            best_arch_loss = lv;
        }
    }
    let has_metallic_peaks =
        ref_feat.crest_body >= 0.85 || ref_feat.crest_trans >= 0.90 || ref_feat.centroid_body >= 1500.0;
    if has_metallic_peaks || best_rm_probe_loss <= best_arch_loss * 1.15 + 0.25 {
        report_subprogress(
            SUBSTAGE_COARSE_SWEEP,
            55,
            1,
            1,
            best_arch_loss.min(best_rm_probe_loss),
        );
        let rm_full = build_drum_rm_sync_full_grid(eff_pitch, ms);
        let rm_losses = eval_drum_cands(
            &rm_full,
            None,
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
        );
        coarse_cands.extend(rm_full);
        coarse_losses.extend(rm_losses);
    }

    let mut scored: Vec<(f32, usize, SidGenome)> = coarse_losses
        .into_iter()
        .zip(coarse_cands.into_iter())
        .enumerate()
        .map(|(idx, (lv, g))| (lv, idx, g))
        .collect();

    scored.sort_by(|a, b| {
        a.0.partial_cmp(&b.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.1.cmp(&b.1))
    });

    let best_rm_stage1 = scored.iter().find(|(_, _, g)| genome_uses_mod_flag(g)).map(|x| x.2);
    let mut best_loss = scored[0].0;
    let mut best_g = scored[0].2;
    let is_broadband_noise_ref = ref_feat.flatness_body >= 0.20;
    report_subprogress(SUBSTAGE_COARSE_SWEEP, 95, 1, 1, best_loss);

    // Stage 2: Local coordinate refinement on top-2 coarse winners
    for (seed_idx, &(seed_loss, _, seed_g)) in scored.iter().take(2).enumerate() {
        report_subprogress(SUBSTAGE_LOCAL_POLISH, (10 + seed_idx * 25) as u8, 1, 1, best_loss);
        let mut cur_loss = seed_loss;
        let mut cur_g = seed_g;

        // 2a. Refine D (0..15), S (0..15), R (0..15)
        let base_a = cur_g.ad & 0xF0;
        let cur_d = cur_g.ad & 0x0F;
        let d_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&d_try| d_try != cur_d)
            .map(|d_try| {
                let mut tg = cur_g;
                tg.ad = base_a | d_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &d_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(d_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let base_r = cur_g.sr & 0x0F;
        let cur_s = (cur_g.sr >> 4) & 0x0F;
        let s_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&s_try| s_try != cur_s)
            .map(|s_try| {
                let mut tg = cur_g;
                tg.sr = (s_try << 4) | base_r;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &s_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(s_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let base_s = (cur_g.sr >> 4) & 0x0F;
        let cur_r = cur_g.sr & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&r_try| r_try != cur_r)
            .map(|r_try| {
                let mut tg = cur_g;
                tg.sr = (base_s << 4) | r_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &r_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(r_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        // 2b. Refine wavetable pitch bytes & 0xF1/0xF2 portamento speeds
        let wt_len = (cur_g.wt_len as usize).min(8);
        for row_i in 0..wt_len {
            let w_b = cur_g.wt_wave[row_i];
            let n_b = cur_g.wt_note[row_i];
            if w_b >= 0xF0 {
                let cmd = w_b & 0x0F;
                if cmd == 0x01 || cmd == 0x02 {
                    let mut p_cands = Vec::new();
                    for &delta in &[-32i32, -16, -8, -4, 4, 8, 16, 32] {
                        let new_spd = (n_b as i32 + delta).clamp(0, 240) as u8;
                        if new_spd != n_b {
                            let mut tg = cur_g;
                            tg.wt_note[row_i] = new_spd;
                            sanitize_drum_genome(&mut tg, eff_pitch, ms);
                            p_cands.push(tg);
                        }
                    }
                    for (lv, tg) in eval_drum_cands(
                        &p_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
                    )
                    .into_iter()
                    .zip(p_cands.into_iter())
                    {
                        if lv < cur_loss {
                            cur_loss = lv;
                            cur_g = tg;
                        }
                    }
                }
                continue;
            }
            if w_b <= 0x0F || n_b == 0x80 {
                continue;
            }
            let mut n_cands = Vec::new();
            for &delta in &[-12i32, -7, -4, -2, 2, 4, 7, 12] {
                let mut tg = cur_g;
                if n_b > 0x80 {
                    let new_abs = ((n_b & 0x7F) as i32 + delta).clamp(6, 95) as u8;
                    tg.wt_note[row_i] = 0x80 | new_abs;
                } else {
                    let new_rel = (n_b as i32 + delta).clamp(0, 36) as u8;
                    tg.wt_note[row_i] = new_rel;
                }
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                n_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &n_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(n_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2c. Refine waveform choices on each waveform row (0x10..0xEF), incl. 8580 combo waves
        let cur_len = (cur_g.wt_len as usize).min(16);
        let last_wave_idx = (0..cur_len).rfind(|&i| (0x10..0xF0).contains(&cur_g.wt_wave[i]));
        for row_i in 0..cur_len {
            let w_b = cur_g.wt_wave[row_i];
            if !(0x10..0xF0).contains(&w_b) {
                continue;
            }
            if is_broadband_noise_ref && Some(row_i) == last_wave_idx && (w_b & 0xF0) == 0x80 {
                continue;
            }
            let mut w_cands = Vec::new();
            for &w_try in &[
                0x11u8, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81,
                0x15, 0x35, 0x55, 0x65, 0x75,
                0x13, 0x33, 0x53, 0x63, 0x73,
                0x17, 0x37, 0x57, 0x77,
            ] {
                if w_try == w_b {
                    continue;
                }
                if is_broadband_noise_ref && Some(row_i) == last_wave_idx && (w_try & 0xF0) != 0x80 {
                    continue;
                }
                let mut tg = cur_g;
                tg.wt_wave[row_i] = w_try;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                w_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &w_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(w_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2d. Refine pulse width (incl. narrow pure-pulse) + PulseTable attack ramp & LFO
        if genome_uses_pulse(&cur_g) {
            let mut pw_cands: Vec<SidGenome> = [0x0080u16, 0x0140, 0x0200, 0x0340, 0x0480, 0x0600, 0x0740]
                .iter()
                .map(|&pw_try| {
                    let mut tg = cur_g;
                    tg.pt_init = pw_try;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for &(att_t, att_d) in &[(3u8, 24i8), (6, 28), (10, 20), (4, -24), (8, -28)] {
                let mut tg = cur_g;
                tg.pt_att_ticks = att_t;
                tg.pt_att_delta = att_d;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                pw_cands.push(tg);
            }
            for &(lfo_t, lfo_s) in &[(3u8, 20u8), (5, 24), (4, 16)] {
                let mut tg = cur_g;
                tg.pt_lfo_ticks = lfo_t;
                tg.pt_lfo_speed = lfo_s;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                pw_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &pw_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(pw_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2e. Refine or insert delay ticks (enabled for 1x speed as well)
        {
            let cur_n = (cur_g.wt_len as usize).min(16);
            let mut ins_cands = Vec::new();
            for ins_pos in [1usize, 2, 3] {
                if cur_n <= 15
                    && ins_pos < cur_n
                    && (0x10..0xF0).contains(&cur_g.wt_wave[ins_pos])
                    && (0x10..0xF0).contains(&cur_g.wt_wave[ins_pos - 1])
                {
                    for d_try in [1u8, 2, 3, 4] {
                        let mut tg = cur_g;
                        for j in (ins_pos..cur_n).rev() {
                            tg.wt_wave[j + 1] = tg.wt_wave[j];
                            tg.wt_note[j + 1] = tg.wt_note[j];
                        }
                        tg.wt_wave[ins_pos] = d_try;
                        tg.wt_note[ins_pos] = 0x80;
                        tg.wt_len = (cur_n + 1) as u8;
                        if tg.wt_loop >= ins_pos as i8 {
                            tg.wt_loop += 1;
                        }
                        sanitize_drum_genome(&mut tg, eff_pitch, ms);
                        ins_cands.push(tg);
                    }
                }
            }
            if !ins_cands.is_empty() {
                for (lv, tg) in eval_drum_cands(
                    &ins_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
                )
                .into_iter()
                .zip(ins_cands.into_iter())
                {
                    if lv < cur_loss {
                        cur_loss = lv;
                        cur_g = tg;
                    }
                }
            }
        }
        let cur_n = (cur_g.wt_len as usize).min(16);
        for row_i in 0..cur_n {
            let w_b = cur_g.wt_wave[row_i];
            if (1..=0x0F).contains(&w_b) {
                let d_cands: Vec<SidGenome> = [1u8, 2, 3, 4, 6]
                    .iter()
                    .copied()
                    .filter(|&d_try| d_try != w_b)
                    .map(|d_try| {
                        let mut tg = cur_g;
                        tg.wt_wave[row_i] = d_try;
                        tg.wt_note[row_i] = 0x80;
                        sanitize_drum_genome(&mut tg, eff_pitch, ms);
                        tg
                    })
                    .collect();
                if !d_cands.is_empty() {
                    for (lv, tg) in eval_drum_cands(
                        &d_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
                    )
                    .into_iter()
                    .zip(d_cands.into_iter())
                    {
                        if lv < cur_loss {
                            cur_loss = lv;
                            cur_g = tg;
                        }
                    }
                }
            }
        }

        // 2f. Noise-shimmer WT loop refinement for broadband percussion
        let cur_n = (cur_g.wt_len as usize).min(16);
        if is_broadband_noise_ref && cur_g.wt_loop < 0 && cur_n > 0 && cur_n <= 14 {
            let last_w = cur_g.wt_wave[cur_n - 1];
            let last_n = cur_g.wt_note[cur_n - 1];
            if (last_w & 0xF0) == 0x80 && (0x10..0xF0).contains(&last_w) && last_n > 0x80 {
                let base_n = (last_n & 0x7F) as i32;
                let shim_cands: Vec<SidGenome> = [-8i32, -5, 5, 8]
                    .iter()
                    .filter_map(|&delta_sh| {
                        let alt_n = (base_n + delta_sh).clamp(6, 95);
                        if alt_n == base_n {
                            return None;
                        }
                        let mut tg = cur_g;
                        let loop_start = (cur_n - 1) as i8;
                        tg.wt_wave[cur_n] = 0x81;
                        tg.wt_note[cur_n] = 0x80 | (alt_n as u8);
                        tg.wt_len = (cur_n + 1) as u8;
                        tg.wt_loop = loop_start;
                        sanitize_drum_genome(&mut tg, eff_pitch, ms);
                        Some(tg)
                    })
                    .collect();
                if !shim_cands.is_empty() {
                    for (lv, tg) in eval_drum_cands(
                        &shim_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
                    )
                    .into_iter()
                    .zip(shim_cands.into_iter())
                    {
                        if lv < cur_loss {
                            cur_loss = lv;
                            cur_g = tg;
                        }
                    }
                }
            }
        }

        // 2g. RingMod / Hard-Sync ratio coordinate refinement
        if genome_uses_mod_flag(&cur_g) {
            let rm_cands: Vec<SidGenome> = [-8i32, -5, -3, -2, -1, 1, 2, 3, 5, 8]
                .iter()
                .map(|&cstep| {
                    let mut tg = cur_g;
                    tg.ring_mod_ratio =
                        (tg.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 14.0);
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for (lv, tg) in eval_drum_cands(
                &rm_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(rm_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        // 2g. 16-bit microtuning per 1-tick portamento nudge + 0xF5/0xF6 mid-note ADSR polish
        let cur_n = (cur_g.wt_len as usize).min(16);
        if cur_n == 1 && (0x10..0xF0).contains(&cur_g.wt_wave[0]) && (cur_g.wt_wave[0] & 0xF0) != 0x80 {
            let mut nudge_cands = Vec::with_capacity(10);
            for &cmd in &[0xF1u8, 0xF2u8] {
                for &step in &[4u8, 10, 18, 28, 40] {
                    let mut tg = cur_g;
                    tg.wt_wave[1] = cmd;
                    tg.wt_note[1] = step;
                    tg.wt_wave[2] = 0xF1;
                    tg.wt_note[2] = 0x00;
                    tg.wt_len = 3;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    nudge_cands.push(tg);
                }
            }
            for (lv, tg) in eval_drum_cands(
                &nudge_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(nudge_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }
        // Try appending a 0xF6 (SETSR) decay-knee (both on cur_g and coupled high-S initial + steep drop for Kicks)
        let cur_n = (cur_g.wt_len as usize).min(16);
        let has_f6 = (0..cur_n).any(|i| cur_g.wt_wave[i] == 0xF6);
        if !has_f6 && cur_n <= 14 && cur_g.wt_loop < 0 {
            let d1_row = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };
            let mut f6_cands = Vec::with_capacity(14);
            for &sr_knee in &[0x14u8, 0x25, 0x36, 0x06, 0x48] {
                let mut tg = cur_g;
                tg.wt_wave[cur_n] = d1_row;
                tg.wt_note[cur_n] = 0x80;
                tg.wt_wave[cur_n + 1] = 0xF6;
                tg.wt_note[cur_n + 1] = sr_knee;
                tg.wt_len = (cur_n + 2) as u8;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                f6_cands.push(tg);
            }
            // Coupled 2-segment Kick-Knee: high initial Sustain (S=14..15) for Frame 0-1 + steep 0xF6 drop
            for &(ad_init, sr_init, f6_sr) in &[
                (0x03u8, 0xE6u8, 0x04u8),
                (0x04, 0xF6, 0x05),
                (0x14, 0xF5, 0x06),
                (0x02, 0xE4, 0x15),
            ] {
                let mut tg = cur_g;
                tg.ad = ad_init;
                tg.sr = sr_init;
                tg.wt_wave[cur_n] = d1_row;
                tg.wt_note[cur_n] = 0x80;
                tg.wt_wave[cur_n + 1] = 0xF6;
                tg.wt_note[cur_n + 1] = f6_sr;
                tg.wt_len = (cur_n + 2) as u8;
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                f6_cands.push(tg);
            }
            for (lv, tg) in eval_drum_cands(
                &f6_cands, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(f6_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        if cur_loss < best_loss {
            best_loss = cur_loss;
            best_g = cur_g;
        }
        report_subprogress(SUBSTAGE_LOCAL_POLISH, (35 + seed_idx * 25) as u8, 1, 1, best_loss);
    }

    // Stage 3: Stochastic Boltzmann SA polish if iterations > 0 (no artificial 120-step cap or early greedy bailout)
    if iterations > 0 {
        let mut rng = SmallRng::seed_from_u64(task_seed);
        let mut no_improve = 0usize;
        let max_steps = iterations as usize;
        let has_mod = genome_uses_mod_flag(&best_g);
        let mut cur_sa_g = best_g;
        let mut cur_sa_l = best_loss;
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 60, 1, 1, best_loss);
        for step in 0..max_steps {
            let mut tg = cur_sa_g;
            let op = rng.random_range(0..if has_mod { 5 } else { 4 });
            if op == 0 {
                let a = tg.ad & 0xF0;
                let d = ((tg.ad & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let s = (((tg.sr >> 4) & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let r = ((tg.sr & 0x0F) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                tg.ad = a | d;
                tg.sr = (s << 4) | r;
            } else if op == 1 {
                let n = (tg.wt_len as usize).min(16);
                if n > 0 {
                    let row_i = rng.random_range(0..n);
                    let wb = tg.wt_wave[row_i];
                    let nb = tg.wt_note[row_i];
                    if (0x10..0xF0).contains(&wb) && nb != 0x80 {
                        let delta = rng.random_range(-4..=4);
                        if nb > 0x80 {
                            tg.wt_note[row_i] =
                                0x80 | (((nb & 0x7F) as i32 + delta).clamp(6, 95) as u8);
                        } else {
                            tg.wt_note[row_i] = (nb as i32 + delta).clamp(0, 36) as u8;
                        }
                    } else if wb >= 0xF0 && ((wb & 0x0F) == 0x01 || (wb & 0x0F) == 0x02) {
                        let delta = rng.random_range(-16..=16);
                        tg.wt_note[row_i] = (nb as i32 + delta).clamp(0, 240) as u8;
                    }
                }
            } else if op == 2 && genome_uses_pulse(&tg) {
                if rng.random_range(0..3) == 0 {
                    tg.pt_att_ticks = rng.random_range(0..=10);
                    tg.pt_att_delta = rng.random_range(-28..=28);
                } else {
                    let pw_delta = rng.random_range(-128..=128);
                    tg.pt_init = (tg.pt_init as i32 + pw_delta).clamp(0x0018, 0x0FC0) as u16;
                }
            } else if op == 3 {
                mutate_drum_wt_structural(&mut tg, &mut rng, eff_pitch, ms);
            } else if genome_uses_mod_flag(&tg) {
                let step = rng.random_range(-5i32..=5);
                tg.ring_mod_ratio =
                    (tg.ring_mod_ratio * 2.0f32.powf((step as f32) / 60.0)).clamp(0.35, 14.0);
            }
            sanitize_drum_genome(&mut tg, eff_pitch, ms);
            if tg == cur_sa_g {
                no_improve += 1;
                if no_improve >= 60 {
                    break;
                }
                continue;
            }
            let lv = eval_drum_dual_gate(
                &tg, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            let temp = (0.12 * (1.0 - (step as f32) / (max_steps.max(1) as f32))).max(0.01);
            let delta = lv - cur_sa_l;
            if delta < -1e-4 || (delta > 0.0 && rng.random::<f32>() < (-delta / temp).exp()) {
                cur_sa_l = lv;
                cur_sa_g = tg;
                if lv < best_loss - 1e-4 {
                    best_loss = lv;
                    best_g = tg;
                    no_improve = 0;
                } else {
                    no_improve += 1;
                }
            } else {
                no_improve += 1;
            }
            if no_improve >= 60 {
                break;
            }
            if (step & 7) == 7 || step + 1 == max_steps {
                let pct = (60 + ((step + 1) * 35) / max_steps.max(1)).min(95) as u8;
                report_subprogress(SUBSTAGE_LOCAL_POLISH, pct, 1, 1, best_loss);
            }
        }
    }

    sanitize_drum_genome(&mut best_g, eff_pitch, ms);
    let dry_best_g = best_g;
    let dry_best_loss = best_loss;
    report_subprogress(SUBSTAGE_LOCAL_POLISH, 95, 1, 1, dry_best_loss);

    if !enable_filter_cotune {
        return (
            dry_best_g,
            dry_best_loss,
            dry_best_g,
            FilterSpec::default(),
            init_loss,
            dry_best_loss,
        );
    }

    // Stage 4: Filter-aware Top-K diverse Stage-1 screening + Clean/RingMod/Analytical bases
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let mut filter_bases: Vec<SidGenome> = Vec::with_capacity(28);
    let mut seen_bases: HashSet<DrumBaseKey> = HashSet::new();
    let mut push_base = |mut cand: SidGenome| {
        sanitize_drum_genome(&mut cand, eff_pitch, ms);
        if seen_bases.insert(drum_base_key(&cand)) {
            filter_bases.push(cand);
        }
    };

    push_base(best_g);
    if let Some(rm_g) = best_rm_stage1 {
        push_base(rm_g);
    }
    // Diverse Stage-1 winners across structural families (multi-row snares, pitch-drops, combo, RM)
    let mut seen_families: HashSet<(u8, u8)> = HashSet::new();
    let mut diverse_added = 0usize;
    for &(_, _, cand) in &scored {
        let len_bucket = (cand.wt_len.min(16) > 1) as u8;
        let lead_fam = cand.wt_wave[0] & 0xF0;
        if seen_families.insert((lead_fam, len_bucket)) || diverse_added < 8 {
            push_base(cand);
            diverse_added += 1;
            if diverse_added >= 12 {
                break;
            }
        }
    }
    for &a_seed in analytical_seeds.iter().take(4) {
        push_base(a_seed);
    }

    // Clean 0x81 Noise bases (crucial when HP/BP removes need for sawtooth/chirp workarounds)
    let best_env = (best_g.ad, best_g.sr);
    for &(n_note, env_pair) in &[
        (0xDFu8, best_env),
        (0xD8u8, best_env),
        (0xCFu8, best_env),
        (0xDFu8, (0x0A, 0x3A)),
        (0xD8u8, (0x07, 0x07)),
    ] {
        push_base(make_drum_genome(
            &[(0x81, n_note)],
            0x0400,
            -1,
            env_pair.0,
            env_pair.1,
            gt_hr,
            1.498,
            eff_pitch,
            ms,
        ));
    }

    // Clean 0x11 Tri and 0x51 Tri+Pulse bases
    for &w in &[0x11u8, 0x51u8] {
        let mut cg = best_g;
        let first_n = (0..(cg.wt_len as usize).min(8))
            .find(|&i| (0x10..0xF0).contains(&cg.wt_wave[i]))
            .map_or(0xBAu8, |i| cg.wt_note[i]);
        let clean_n = if first_n == 0x80 { 0xBA } else { first_n };
        cg.wt_len = 1;
        cg.wt_loop = -1;
        cg.wt_wave = [0; 16];
        cg.wt_note = [0; 16];
        cg.wt_wave[0] = w;
        cg.wt_note[0] = clean_n;
        push_base(cg);
    }

    // Clean RingMod / Sync bases (0x15 / 0x55 / 0x57) seeded from best_rm_stage1 or tonal pitch
    let rm_ref_g = best_rm_stage1.unwrap_or(best_g);
    let rm_pitch = (0..(rm_ref_g.wt_len as usize).min(8))
        .find(|&i| (0x10..0xF0).contains(&rm_ref_g.wt_wave[i]) && rm_ref_g.wt_note[i] != 0x80)
        .map_or(0xBCu8, |i| rm_ref_g.wt_note[i]);
    let rm_ratio = if genome_uses_mod_flag(&rm_ref_g) {
        rm_ref_g.ring_mod_ratio
    } else {
        1.587
    };
    for &w in &[0x15u8, 0x55u8, 0x57u8] {
        push_base(make_drum_genome(
            &[(w, rm_pitch)],
            0x0500,
            -1,
            rm_ref_g.ad,
            rm_ref_g.sr,
            gt_hr,
            rm_ratio,
            eff_pitch,
            ms,
        ));
    }

    let mut filter_grid = build_drum_filter_grid();
    filter_grid.extend(analytical_filters);
    report_subprogress(SUBSTAGE_FILTER_GRID, 10, 1, 1, dry_best_loss);
    let (mut best_fl, mut best_fg, mut best_ff) = screen_filter_grid_for_bases(
        &filter_bases,
        &filter_grid,
        dry_best_loss,
        best_g,
        FilterSpec::default(),
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        use_par,
    );
    report_subprogress(SUBSTAGE_FILTER_GRID, 65, 1, 1, best_fl.min(dry_best_loss));

    if best_ff.filt_enabled != 0 {
        polish_drum_filtered_pair(
            &mut best_fg,
            &mut best_ff,
            &mut best_fl,
            eff_pitch,
            ms,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
            false,
        );
    }

    let (mut cur_g, mut cur_f, mut cur_loss) =
        if best_ff.filt_enabled != 0 && best_fl <= dry_best_loss - 0.02 {
            (best_fg, best_ff, best_fl)
        } else {
            (best_g, FilterSpec::default(), dry_best_loss)
        };
    report_subprogress(SUBSTAGE_FILTER_GRID, 95, 1, 1, cur_loss);

    // Stage 5: Full Adaptive Polish & Joint Simulated Annealing (always runs, no >1.8 cutoff)
    {
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 10, 1, 1, cur_loss);
        let f_snap = (cur_f.filt_enabled != 0).then_some(cur_f);

        // R1. Full Release R=0..=15 sweep + (S, R) gated-sustain sweep
        let base_s = (cur_g.sr >> 4) & 0x0F;
        let cur_r = cur_g.sr & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&r_try| r_try != cur_r)
            .map(|r_try| {
                let mut tg = cur_g;
                tg.sr = (base_s << 4) | r_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &r_cands, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(r_cands.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        let mut sr_cands = Vec::new();
        for &s_try in &[15u8, 12, 8, 4, 0] {
            for &r_try in &[0u8, 1, 2, 3, 5, 8, 10, 13] {
                let sr_new = (s_try << 4) | r_try;
                if sr_new != cur_g.sr {
                    let mut tg = cur_g;
                    tg.sr = sr_new;
                    sr_cands.push(tg);
                }
                if s_try >= 8 {
                    let mut tg_d = cur_g;
                    tg_d.sr = sr_new;
                    tg_d.ad = cur_g.ad & 0xF0;
                    if tg_d.sr != cur_g.sr || tg_d.ad != cur_g.ad {
                        sr_cands.push(tg_d);
                    }
                }
            }
        }
        if !sr_cands.is_empty() {
            for (lv, tg) in eval_drum_cands(
                &sr_cands, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(sr_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        let base_s2 = (cur_g.sr >> 4) & 0x0F;
        let cur_r2 = cur_g.sr & 0x0F;
        let r_cands2: Vec<SidGenome> = (0..=15u8)
            .filter(|&r_try| r_try != cur_r2)
            .map(|r_try| {
                let mut tg = cur_g;
                tg.sr = (base_s2 << 4) | r_try;
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &r_cands2, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        )
        .into_iter()
        .zip(r_cands2.into_iter())
        {
            if lv < cur_loss {
                cur_loss = lv;
                cur_g = tg;
            }
        }

        // R2. Simultaneous octave shift (±12, ±24 semitones) on all tonal WT rows + filter re-screen
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 25, 1, 1, cur_loss);
        let c_note = (eff_pitch - 12).clamp(0, 95);
        let mut oct_cands: Vec<SidGenome> = Vec::new();
        for &shift in &[-24i32, -12, 12, 24] {
            let mut tg = cur_g;
            let mut changed = false;
            let wn = (tg.wt_len as usize).min(8);
            for i in 0..wn {
                let wb = tg.wt_wave[i];
                let nb = tg.wt_note[i];
                if (0x10..0xF0).contains(&wb) && (wb & 0xF0) != 0x80 && nb != 0x80 {
                    let abs_base = if nb > 0x80 {
                        (nb & 0x7F) as i32
                    } else {
                        c_note + nb as i32
                    };
                    let shifted = (abs_base + shift).clamp(6, 95) as u8;
                    tg.wt_note[i] = 0x80 | shifted;
                    changed = true;
                }
            }
            if changed {
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                oct_cands.push(tg);
            }
        }
        if !oct_cands.is_empty() {
            for (lv, tg) in eval_drum_cands(
                &oct_cands, f_snap.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(oct_cands.iter().copied())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
            let (ofl, ofg, off) = screen_filter_grid_for_bases(
                &oct_cands,
                &filter_grid,
                cur_loss,
                cur_g,
                cur_f,
                eff_pitch,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
                use_par,
            );
            if ofl < cur_loss {
                cur_loss = ofl;
                cur_g = ofg;
                cur_f = off;
                polish_drum_filtered_pair(
                    &mut cur_g,
                    &mut cur_f,
                    &mut cur_loss,
                    eff_pitch,
                    ms,
                    gate_long,
                    gate_short,
                    n_target,
                    &ref_feat,
                    &renderer,
                    use_par,
                    true,
                );
            }
        }

        // R3. Soft Attack (A=1..=8, 8..100 ms) + Upward & Bidirectional Pitch-Arc (0xF1/0xF2) seeds
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 40, 1, 1, cur_loss);
        let f_snap_r3 = (cur_f.filt_enabled != 0).then_some(cur_f);
        let cur_a_r3 = (cur_g.ad >> 4) & 0x0F;
        let a_cands: Vec<SidGenome> = (1..=8u8)
            .filter(|&a_try| a_try != cur_a_r3)
            .map(|a_try| {
                let mut tg = cur_g;
                tg.ad = (a_try << 4) | (tg.ad & 0x0F);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                tg
            })
            .collect();
        if !a_cands.is_empty() {
            for (lv, tg) in eval_drum_cands(
                &a_cands, f_snap_r3.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
            )
            .into_iter()
            .zip(a_cands.into_iter())
            {
                if lv < cur_loss {
                    cur_loss = lv;
                    cur_g = tg;
                }
            }
        }

        let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
        let p_up = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;
        let d_hold = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let d_arc1 = ((3.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let d_arc2 = ((6.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let mut swell_cands: Vec<SidGenome> = Vec::with_capacity(560);
        for &w in &[0x11u8, 0x51, 0x15] {
            for &note_b in &[0x9Eu8, 0xA8, 0xB2, 0xBC, 0xC6] {
                for &spd in &[p_up(0x18), p_up(0x40), p_up(0x88)] {
                    for &(ad_v, sr_v) in &[
                        (0x28u8, 0x08u8),
                        (0x49u8, 0x09u8),
                        (0x69u8, 0x09u8),
                        (0x7Au8, 0xC5u8),
                        (0x88u8, 0x07u8),
                        (0x8Au8, 0x86u8),
                    ] {
                        swell_cands.push(make_drum_genome(
                            &[(w, note_b), (0xF1, spd)],
                            0x0500,
                            -1,
                            ad_v,
                            sr_v,
                            gt_hr,
                            1.498,
                            eff_pitch,
                            ms,
                        ));
                        swell_cands.push(make_drum_genome(
                            &[(w, note_b), (0xF1, spd), (d_hold, 0x80), (0xF1, 0x00)],
                            0x0500,
                            -1,
                            ad_v,
                            sr_v,
                            gt_hr,
                            1.498,
                            eff_pitch,
                            ms,
                        ));
                    }
                }
            }
        }
        // 1-tick breath puff + upward bend + hold (struck/rubbed tonal drums with transient)
        for &note_b in &[0xAEu8, 0xB4, 0xBA, 0xC0] {
            for &spd in &[p_up(0x10), p_up(0x30)] {
                for &(ad_v, sr_v) in &[(0x29u8, 0x09u8), (0x49u8, 0x09u8), (0x5Au8, 0x09u8)] {
                    swell_cands.push(make_drum_genome(
                        &[
                            (0x81, 0xC0),
                            (0x11, note_b),
                            (0xF1, spd),
                            (d_hold, 0x80),
                            (0xF1, 0x00),
                        ],
                        0x0500,
                        -1,
                        ad_v,
                        sr_v,
                        gt_hr,
                        1.498,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
        // Bidirectional pitch-arc seeds: 0xF1 -> delay -> 0xF2 and 0xF2 -> delay -> 0xF1
        for &w in &[0x11u8, 0x51] {
            for &note_b in &[0xA4u8, 0xAE, 0xB6, 0xBE] {
                for &(s1, s2) in &[(0x28i32, 0x24i32), (0x50, 0x40), (0x90, 0x70)] {
                    let sp1 = p_up(s1);
                    let sp2 = p_up(s2);
                    for &d_arc in &[d_arc1, d_arc2] {
                        for &(ad_v, sr_v) in &[(0x39u8, 0x09u8), (0x6Au8, 0x0Au8), (0x8Au8, 0x87u8)] {
                            // Up -> Down arc
                            swell_cands.push(make_drum_genome(
                                &[(w, note_b), (0xF1, sp1), (d_arc, 0x80), (0xF2, sp2)],
                                0x0500,
                                -1,
                                ad_v,
                                sr_v,
                                gt_hr,
                                1.498,
                                eff_pitch,
                                ms,
                            ));
                            // Down -> Up arc
                            swell_cands.push(make_drum_genome(
                                &[(w, note_b), (0xF2, sp1), (d_arc, 0x80), (0xF1, sp2)],
                                0x0500,
                                -1,
                                ad_v,
                                sr_v,
                                gt_hr,
                                1.498,
                                eff_pitch,
                                ms,
                            ));
                        }
                    }
                }
            }
        }
        let swell_losses = eval_drum_cands(
            &swell_cands, f_snap_r3.as_ref(), eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer, use_par,
        );
        let mut swell_ranked: Vec<(f32, usize, SidGenome)> = swell_losses
            .into_iter()
            .zip(swell_cands.into_iter())
            .enumerate()
            .map(|(i, (l, g))| (l, i, g))
            .collect();
        swell_ranked.sort_by(|a, b| a.0.total_cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
        if let Some(&(best_sw_l, _, best_sw_g)) = swell_ranked.first() {
            if best_sw_l < cur_loss {
                cur_loss = best_sw_l;
                cur_g = best_sw_g;
            }
        }
        let top_swell: Vec<SidGenome> = swell_ranked.into_iter().take(2).map(|x| x.2).collect();
        let (sfl, sfg, sff) = screen_filter_grid_for_bases(
            &top_swell,
            &filter_grid,
            cur_loss,
            cur_g,
            cur_f,
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            use_par,
        );
        if sfl < cur_loss {
            cur_loss = sfl;
            cur_g = sfg;
            cur_f = sff;
            polish_drum_filtered_pair(
                &mut cur_g,
                &mut cur_f,
                &mut cur_loss,
                eff_pitch,
                ms,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
                use_par,
                true,
            );
        }

        // R4. Joint (Genome, FilterSpec) Simulated Annealing with structural WT mutations
        // Unified PBT funnel + branch re-anchoring + scaled patience (mirrors 1V search)
        let filt_modes: [u8; 7] = [0x90, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        let sa_restarts: u64 = if iterations >= 240 { 8 } else if iterations >= 120 { 6 } else { 4 };
        let sa_steps: usize = (iterations as usize).clamp(80, 260);
        report_subprogress(
            SUBSTAGE_LOCAL_POLISH,
            50,
            sa_restarts as u8,
            sa_restarts as u8,
            cur_loss,
        );
        let init_r4_loss = cur_loss;
        let init_r4_g = cur_g;
        let init_r4_f = cur_f;

        #[inline]
        fn drum_pair_key(p: &(SidGenome, FilterSpec)) -> u64 {
            let (ref g, ref f) = *p;
            let mut h = 0xCBF2_9CE4_8422_2325u64;
            for &b in &[
                g.ad,
                g.sr,
                g.wt_len,
                g.wt_wave[0],
                g.wt_note[0],
                g.wt_wave[1],
                g.wt_note[1],
                (g.pt_init & 0xFF) as u8,
                (g.pt_init >> 8) as u8,
                f.filt_enabled,
                f.filt_mode,
                f.filt_cutoff,
                f.filt_res,
                f.filt_env_start,
                f.filt_env_ticks,
                f.filt_stage2_delay,
                f.filt_stage2_cutoff,
            ] {
                h ^= b as u64;
                h = h.wrapping_mul(0x0100_0000_01B3);
            }
            h
        }

        #[inline]
        fn record_top_drum_pair(
            top: &mut Vec<(f32, (SidGenome, FilterSpec))>,
            loss: f32,
            pair: (SidGenome, FilterSpec),
        ) {
            if !loss.is_finite() {
                return;
            }
            let key = drum_pair_key(&pair);
            if let Some(pos) = top.iter().position(|(_, p)| drum_pair_key(p) == key) {
                if loss < top[pos].0 {
                    top[pos] = (loss, pair);
                }
            } else if top.len() < 6 {
                top.push((loss, pair));
            } else if let Some((wi, &wl)) = top
                .iter()
                .enumerate()
                .max_by(|a, b| a.1 .0.total_cmp(&b.1 .0))
                .map(|(i, x)| (i, &x.0))
            {
                if loss < wl {
                    top[wi] = (loss, pair);
                }
            }
        }

        struct DrumR4State {
            restart_k: u64,
            rg: SidGenome,
            rf: FilterSpec,
            r_loss: f32,
            local_best_loss: f32,
            plateau_best_loss: f32,
            sig_best_loss: f32,
            local_best_g: SidGenome,
            local_best_f: FilterSpec,
            no_improve: usize,
            no_sig_improve: usize,
            last_reanchor_no_improve: usize,
            reanchor_count: usize,
            top_local: Vec<(f32, (SidGenome, FilterSpec))>,
            active: bool,
            rng: SmallRng,
        }

        let init_drum_state = |restart_k: u64| -> DrumR4State {
            let mut rng =
                SmallRng::seed_from_u64(task_seed.wrapping_add(restart_k.wrapping_mul(0x9E37_79B9)));
            // Diversify restarts across top filter_bases instead of all starting from cur_g
            let mut rg = if restart_k >= 2 && (restart_k as usize) < filter_bases.len() {
                filter_bases[restart_k as usize]
            } else {
                init_r4_g
            };
            let mut rf = init_r4_f;

            if restart_k > 1 {
                let a_n = ((rg.ad >> 4) as i32 + rng.random_range(-2..=3)).clamp(0, 8) as u8;
                let d_n = ((rg.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s_n = (((rg.sr >> 4) & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                let r_n = ((rg.sr & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                rg.ad = (a_n << 4) | d_n;
                rg.sr = (s_n << 4) | r_n;
                let wn = (rg.wt_len as usize).min(16);
                for i in 0..wn {
                    let wb = rg.wt_wave[i];
                    let nb = rg.wt_note[i];
                    if (0x10..0xF0).contains(&wb) && nb != 0x80 && rng.random_range(0..2) == 0 {
                        let delta = rng.random_range(-8..=8);
                        if nb > 0x80 {
                            rg.wt_note[i] = 0x80 | (((nb & 0x7F) as i32 + delta).clamp(6, 95) as u8);
                        } else {
                            rg.wt_note[i] = (nb as i32 + delta).clamp(0, 36) as u8;
                        }
                    } else if wb >= 0xF0 && ((wb & 0x0F) == 0x01 || (wb & 0x0F) == 0x02) {
                        rg.wt_note[i] = (nb as i32 + rng.random_range(-24..=24)).clamp(0, 240) as u8;
                    }
                }
                if rng.random_range(0..2) == 0 {
                    mutate_drum_wt_structural(&mut rg, &mut rng, eff_pitch, ms);
                }
                sanitize_drum_genome(&mut rg, eff_pitch, ms);
                if rf.filt_enabled != 0 {
                    if rng.random_range(0..3) == 0 {
                        rf.filt_mode = filt_modes[rng.random_range(0..filt_modes.len())];
                    }
                    if rf.filt_env_ticks > 0 {
                        rf.filt_env_start =
                            ((rf.filt_env_start as i32) + rng.random_range(-24..=24)).clamp(0x04, 0xFF) as u8;
                        rf.filt_env_step =
                            ((rf.filt_env_step as i32) + rng.random_range(-4..=4)).clamp(-16, 16) as i8;
                        if rf.filt_env_step == 0 {
                            rf.filt_env_step = -2;
                        }
                    } else {
                        rf.filt_cutoff =
                            ((rf.filt_cutoff as i32) + rng.random_range(-28..=28)).clamp(0x04, 0xFF) as u8;
                    }
                    rf.filt_res = ((rf.filt_res as i32) + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                    sanitize_drum_filter(&mut rf);
                }
            }
            let rf_opt = if rf.filt_enabled != 0 { Some(&rf) } else { None };
            let r_loss = eval_drum_dual_gate(
                &rg, rf_opt, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            let mut local_best_loss = init_r4_loss;
            let mut local_best_g = init_r4_g;
            let mut local_best_f = init_r4_f;
            if r_loss.is_finite() && r_loss < local_best_loss {
                local_best_loss = r_loss;
                local_best_g = rg;
                local_best_f = rf;
            }
            DrumR4State {
                restart_k,
                rg,
                rf,
                r_loss,
                local_best_loss,
                plateau_best_loss: local_best_loss,
                sig_best_loss: local_best_loss,
                local_best_g,
                local_best_f,
                no_improve: 0,
                no_sig_improve: 0,
                last_reanchor_no_improve: 0,
                reanchor_count: 0,
                top_local: vec![(local_best_loss, (local_best_g, local_best_f))],
                active: true,
                rng,
            }
        };

        let mut r4_states: Vec<DrumR4State> = if use_par {
            (1..=sa_restarts).into_par_iter().map(init_drum_state).collect()
        } else {
            (1..=sa_restarts).map(init_drum_state).collect()
        };

        let (plateau_patience, explore_steps, sig_patience) =
            crate::autotune::sa_patience_params(sa_steps);
        let (cp_steps, recent_improve_grace) = crate::autotune::funnel_checkpoints(sa_steps);
        let funnel_enabled = r4_states.len() >= 4;
        let round_span = 12usize;
        let mut next_cp = 0usize;
        let mut step_base = 0usize;

        while step_base < sa_steps {
            let hit_cp = funnel_enabled && next_cp < cp_steps.len() && step_base >= cp_steps[next_cp];
            if hit_cp {
                let active_losses: Vec<(usize, f32, usize)> = r4_states
                    .iter()
                    .enumerate()
                    .filter(|(_, s)| s.active)
                    .map(|(i, s)| (i, s.local_best_loss, s.no_improve))
                    .collect();
                let (donors, laggards) =
                    crate::autotune::select_funnel_laggards(&active_losses, recent_improve_grace);
                if next_cp < 2 && !donors.is_empty() && !laggards.is_empty() {
                    let donor_snaps: Vec<(SidGenome, FilterSpec)> = donors
                        .iter()
                        .map(|&di| (r4_states[di].local_best_g, r4_states[di].local_best_f))
                        .collect();
                    for (li_pos, &idx) in laggards.iter().enumerate() {
                        let (base_g, base_f) = donor_snaps[li_pos % donor_snaps.len()];
                        let (_, other_f) = donor_snaps[(li_pos + 1) % donor_snaps.len()];
                        let st = &mut r4_states[idx];
                        let mut new_g = base_g;
                        let mut new_f = if donor_snaps.len() >= 2 && st.rng.random_bool(0.5) {
                            other_f
                        } else {
                            base_f
                        };
                        mutate_drum_wt_structural(&mut new_g, &mut st.rng, eff_pitch, ms);
                        sanitize_drum_genome(&mut new_g, eff_pitch, ms);
                        sanitize_drum_filter(&mut new_f);
                        let nf_opt = if new_f.filt_enabled != 0 { Some(&new_f) } else { None };
                        let new_l = eval_drum_dual_gate(
                            &new_g, nf_opt, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
                        );
                        st.rg = new_g;
                        st.rf = new_f;
                        st.r_loss = new_l;
                        st.top_local.clear();
                        if new_l.is_finite() {
                            st.local_best_loss = new_l;
                            st.plateau_best_loss = new_l;
                            st.sig_best_loss = new_l;
                            st.local_best_g = new_g;
                            st.local_best_f = new_f;
                            record_top_drum_pair(&mut st.top_local, new_l, (new_g, new_f));
                        }
                        st.no_improve = 0;
                        st.no_sig_improve = 0;
                        st.last_reanchor_no_improve = 0;
                    }
                } else {
                    for idx in laggards {
                        r4_states[idx].active = false;
                    }
                }
                next_cp += 1;
            }

            let active_cnt = r4_states.iter().filter(|s| s.active).count();
            if active_cnt == 0 {
                break;
            }
            let r_best = r4_states
                .iter()
                .map(|s| s.local_best_loss)
                .fold(f32::INFINITY, f32::min)
                .min(cur_loss);
            let r_pct = (50 + (step_base * 37) / sa_steps.max(1)).min(87) as u8;
            report_subprogress(
                SUBSTAGE_LOCAL_POLISH,
                r_pct,
                active_cnt.min(255) as u8,
                sa_restarts as u8,
                r_best,
            );

            let mut round_end = (step_base + round_span).min(sa_steps);
            if funnel_enabled && next_cp < cp_steps.len() && cp_steps[next_cp] > step_base {
                round_end = round_end.min(cp_steps[next_cp]);
            }

            let run_round = |st: &mut DrumR4State| {
                if !st.active {
                    return;
                }
                let reanchor_interval = (plateau_patience / 2).max(6);
                for step_idx in step_base..round_end {
                    if !st.active {
                        break;
                    }
                    let mut tg = st.rg;
                    let mut tf = st.rf;
                    let op = st.rng.random_range(0..7);
                    if op == 0 {
                        let a = ((tg.ad >> 4) as i32 + st.rng.random_range(-2..=2)).clamp(0, 8) as u8;
                        let d = ((tg.ad & 0x0F) as i32 + st.rng.random_range(-2..=2)).clamp(0, 15) as u8;
                        let s = (((tg.sr >> 4) & 0x0F) as i32 + st.rng.random_range(-3..=3)).clamp(0, 15) as u8;
                        let r = ((tg.sr & 0x0F) as i32 + st.rng.random_range(-3..=3)).clamp(0, 15) as u8;
                        tg.ad = (a << 4) | d;
                        tg.sr = (s << 4) | r;
                    } else if op == 1 {
                        let n = (tg.wt_len as usize).min(16);
                        if n > 0 {
                            let row_i = st.rng.random_range(0..n);
                            let wb = tg.wt_wave[row_i];
                            let nb = tg.wt_note[row_i];
                            if (0x10..0xF0).contains(&wb) && nb != 0x80 {
                                let delta = st.rng.random_range(-6..=6);
                                if nb > 0x80 {
                                    tg.wt_note[row_i] =
                                        0x80 | (((nb & 0x7F) as i32 + delta).clamp(6, 95) as u8);
                                } else {
                                    tg.wt_note[row_i] = (nb as i32 + delta).clamp(0, 36) as u8;
                                }
                            } else if wb >= 0xF0 && ((wb & 0x0F) == 0x01 || (wb & 0x0F) == 0x02) {
                                tg.wt_note[row_i] =
                                    (nb as i32 + st.rng.random_range(-20..=20)).clamp(0, 240) as u8;
                            }
                        }
                    } else if op == 2 {
                        if tf.filt_enabled == 0 {
                            tf = FilterSpec {
                                filt_enabled: 1,
                                filt_mode: filt_modes[st.rng.random_range(0..filt_modes.len())],
                                filt_cutoff: st.rng.random_range(0x18u8..=0xE0u8),
                                filt_res: st.rng.random_range(0u8..=14u8),
                                filt_voice_mask: 0x07,
                                ..FilterSpec::default()
                            };
                        } else {
                            if st.rng.random_range(0..4) == 0 {
                                tf.filt_mode = filt_modes[st.rng.random_range(0..filt_modes.len())];
                            }
                            if st.rng.random_range(0..5) == 0 {
                                if tf.filt_lfo_speed > 0 {
                                    tf.filt_lfo_ticks = 0;
                                    tf.filt_lfo_speed = 0;
                                } else {
                                    tf.filt_lfo_ticks = st.rng.random_range(4..=10);
                                    tf.filt_lfo_speed = st.rng.random_range(2..=6);
                                }
                            }
                            if st.rng.random_range(0..5) == 0 {
                                // Transition between static, filt_env, and filt_stage2
                                let mode_t = st.rng.random_range(0..3);
                                if mode_t == 0 {
                                    tf.filt_env_ticks = 0;
                                    tf.filt_env_step = 0;
                                    tf.filt_stage2_delay = 0;
                                } else if mode_t == 1 {
                                    tf.filt_stage2_delay = 0;
                                    tf.filt_env_ticks = st.rng.random_range(4..=12);
                                    tf.filt_env_start = st.rng.random_range(0x20u8..=0xD8u8);
                                    tf.filt_env_step = st.rng.random_range(-16i8..=16i8);
                                    if tf.filt_env_step == 0 {
                                        tf.filt_env_step = -10;
                                    }
                                } else {
                                    tf.filt_env_ticks = 0;
                                    tf.filt_env_step = 0;
                                    tf.filt_stage2_delay = st.rng.random_range(1u8..=3u8);
                                    tf.filt_stage2_mode = filt_modes[st.rng.random_range(0..filt_modes.len())];
                                    tf.filt_stage2_cutoff = st.rng.random_range(0x24u8..=0xD0u8);
                                    tf.filt_stage2_res_mask = (st.rng.random_range(1u8..=12u8) << 4) | 0x07;
                                    if st.rng.random_range(0..3) == 0 {
                                        tf.filt_mode = 0x00;
                                    }
                                }
                            }
                            if tf.filt_stage2_delay > 0 {
                                tf.filt_stage2_cutoff = ((tf.filt_stage2_cutoff as i32)
                                    + st.rng.random_range(-16..=16))
                                    .clamp(0x04, 0xFF) as u8;
                            } else if tf.filt_env_ticks > 0 {
                                tf.filt_env_start = ((tf.filt_env_start as i32)
                                    + st.rng.random_range(-16..=16))
                                    .clamp(0x04, 0xFF) as u8;
                                tf.filt_env_step = ((tf.filt_env_step as i32)
                                    + st.rng.random_range(-3..=3))
                                    .clamp(-16, 16) as i8;
                                if tf.filt_env_step == 0 {
                                    tf.filt_env_step = -2;
                                }
                            } else {
                                tf.filt_cutoff = ((tf.filt_cutoff as i32)
                                    + st.rng.random_range(-16..=16))
                                    .clamp(0x04, 0xFF) as u8;
                            }
                            tf.filt_res = ((tf.filt_res as i32)
                                + st.rng.random_range(-3..=3))
                                .clamp(0, 15) as u8;
                        }
                        sanitize_drum_filter(&mut tf);
                    } else if op == 3 {
                        mutate_drum_wt_structural(&mut tg, &mut st.rng, eff_pitch, ms);
                    } else if op == 4 && genome_uses_pulse(&tg) {
                        if st.rng.random_range(0..3) == 0 {
                            tg.pt_att_ticks = st.rng.random_range(0..=12);
                            tg.pt_att_delta = st.rng.random_range(-30..=30);
                        } else {
                            tg.pt_init = (tg.pt_init as i32 + st.rng.random_range(-128..=128))
                                .clamp(0x0018, 0x0FC0) as u16;
                        }
                    } else if op == 5 && genome_uses_mod_flag(&tg) {
                        let step = st.rng.random_range(-6i32..=6);
                        tg.ring_mod_ratio =
                            (tg.ring_mod_ratio * 2.0f32.powf((step as f32) / 60.0)).clamp(0.35, 14.0);
                    } else {
                        mutate_drum_wt_structural(&mut tg, &mut st.rng, eff_pitch, ms);
                    }
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    if tg == st.rg && tf == st.rf {
                        st.no_improve += 1;
                        st.no_sig_improve += 1;
                    } else {
                        let tf_opt = if tf.filt_enabled != 0 { Some(&tf) } else { None };
                        let lv = eval_drum_dual_gate(
                            &tg, tf_opt, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
                        );
                        let frac = (step_idx as f32) / (sa_steps.max(1) as f32);
                        let temp_start = (st.local_best_loss * 0.08).clamp(0.14, 0.28);
                        let temp = (temp_start * (1.0 - frac)).max(0.015);
                        let delta = lv - st.r_loss;
                        let accept = delta < -1e-4
                            || (delta > 0.0 && st.rng.random::<f32>() < (-delta / temp).exp());
                        if accept {
                            st.r_loss = lv;
                            st.rg = tg;
                            st.rf = tf;
                        }
                        if lv.is_finite() {
                            record_top_drum_pair(&mut st.top_local, lv, (tg, tf));
                            if lv < st.local_best_loss {
                                st.local_best_loss = lv;
                                st.local_best_g = tg;
                                st.local_best_f = tf;
                            }
                            if lv < st.plateau_best_loss - 1e-4 {
                                st.plateau_best_loss = lv;
                                st.no_improve = 0;
                                st.last_reanchor_no_improve = 0;
                            } else {
                                st.no_improve += 1;
                            }
                            if lv < st.sig_best_loss - 0.002 {
                                st.sig_best_loss = lv;
                                st.no_sig_improve = 0;
                            } else {
                                st.no_sig_improve += 1;
                            }
                        } else {
                            st.no_improve += 1;
                            st.no_sig_improve += 1;
                        }
                    }

                    if st.no_improve >= plateau_patience
                        || (step_idx >= explore_steps && st.no_sig_improve >= sig_patience)
                    {
                        st.active = false;
                    } else if st.no_improve > 0
                        && st.no_improve >= st.last_reanchor_no_improve + reanchor_interval
                    {
                        st.last_reanchor_no_improve = st.no_improve;
                        let cur_pair = (st.rg, st.rf);
                        let best_pair = (st.local_best_g, st.local_best_f);
                        if let Some((ra_loss, (ra_g, ra_f))) =
                            crate::autotune::select_reanchor_candidate(
                                &cur_pair,
                                st.local_best_loss,
                                &best_pair,
                                &st.top_local,
                                st.reanchor_count,
                                drum_pair_key,
                            )
                        {
                            st.rg = ra_g;
                            st.rf = ra_f;
                            st.r_loss = ra_loss;
                        }
                        st.reanchor_count += 1;
                    }
                }
            };

            if use_par {
                r4_states.par_iter_mut().for_each(run_round);
            } else {
                r4_states.iter_mut().for_each(run_round);
            }
            step_base = round_end;
        }

        if let Some(best_st) = r4_states
            .into_iter()
            .min_by(|a, b| a.local_best_loss.total_cmp(&b.local_best_loss).then_with(|| a.restart_k.cmp(&b.restart_k)))
        {
            if best_st.local_best_loss < cur_loss {
                cur_loss = best_st.local_best_loss;
                cur_g = best_st.local_best_g;
                cur_f = best_st.local_best_f;
            }
        }
        report_subprogress(SUBSTAGE_LOCAL_POLISH, 88, 1, 1, cur_loss);

        // Verify filter still improves over dry on final rescued winner by >= 0.02
        if cur_f.filt_enabled != 0 {
            let dry_check = eval_drum_dual_gate(
                &cur_g, None, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            if cur_loss > dry_check - 0.02 {
                cur_f = FilterSpec::default();
                cur_loss = dry_check;
            }
        }
        sanitize_drum_genome(&mut cur_g, eff_pitch, ms);
    }

    // Stage 6 (v2.3): Error-Driven 2D Difference-Spectrogram Compass Polish
    report_subprogress(SUBSTAGE_LOCAL_POLISH, 90, 1, 1, cur_loss);
    compass_guided_polish_drum(
        ref_wav,
        &mut cur_g,
        &mut cur_f,
        &mut cur_loss,
        eff_pitch,
        ms,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        use_par,
    );
    report_subprogress(SUBSTAGE_LOCAL_POLISH, 95, 1, 1, cur_loss);

    (dry_best_g, dry_best_loss, cur_g, cur_f, init_loss, cur_loss)
}

#[allow(clippy::too_many_arguments)]
fn compass_guided_polish_drum(
    ref_wav: &[f32],
    cur_g: &mut SidGenome,
    cur_f: &mut FilterSpec,
    cur_loss: &mut f32,
    eff_pitch: i32,
    ms: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
) {
    let c_note = (eff_pitch - 12).clamp(0, 95);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let p_spd = |base: i32| ((base as f64 / ms_scale).round() as i32).clamp(2, 240) as u8;
    let d_hold = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let cut_floor: i32 = if renderer.is_6581 { 0x34 } else { 0x04 };
    let mut any_improved = false;

    for _iter in 0..3 {
        let f_opt = (cur_f.filt_enabled != 0).then_some(cur_f as &FilterSpec);
        let cand_wav = render_drum_wav_for_gate(cur_g, f_opt, eff_pitch, gate_long, n_target, renderer);
        let compass = compute_drum_diff_compass(ref_wav, &cand_wav, renderer.sr);

        let mut cands: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(64);
        let mut push_pair = |mut g: SidGenome, mut f: FilterSpec| {
            sanitize_drum_genome(&mut g, eff_pitch, ms);
            sanitize_drum_filter(&mut f);
            cands.push((g, f));
        };

        // 1. Narrowband pitch dipole correction (|pitch_shift_st| >= 0.6)
        if compass.pitch_shift_st.abs() >= 0.6 {
            let base_shift = (compass.pitch_shift_st.round() as i32).clamp(-24, 24);
            for d in [base_shift - 1, base_shift, base_shift + 1] {
                if d == 0 {
                    continue;
                }
                let mut tg = *cur_g;
                let mut changed = false;
                let wn = (tg.wt_len as usize).min(8);
                for i in 0..wn {
                    let wb = tg.wt_wave[i];
                    let nb = tg.wt_note[i];
                    if (0x10..0xF0).contains(&wb) && (wb & 0xF0) != 0x80 && nb != 0x80 {
                        let abs_n = if nb > 0x80 {
                            (nb & 0x7F) as i32
                        } else {
                            c_note + nb as i32
                        };
                        tg.wt_note[i] = 0x80 | ((abs_n + d).clamp(6, 95) as u8);
                        changed = true;
                    }
                }
                if changed {
                    push_pair(tg, *cur_f);
                    if cur_f.filt_enabled != 0 && cur_f.filt_env_ticks == 0 {
                        let mut sf = *cur_f;
                        sf.filt_cutoff = ((sf.filt_cutoff as i32) + d * 3).clamp(cut_floor, 0xFF) as u8;
                        push_pair(tg, sf);
                    }
                }
            }
            if genome_uses_mod_flag(cur_g) {
                for &extra in &[-1.0f32, 0.0, 1.0] {
                    let st = compass.pitch_shift_st + extra;
                    if st.abs() >= 0.3 {
                        let mut tg = *cur_g;
                        tg.ring_mod_ratio =
                            (tg.ring_mod_ratio * 2.0f32.powf(st / 12.0)).clamp(0.35, 14.0);
                        push_pair(tg, *cur_f);
                    }
                }
            }
        }

        // 2. Pitch slope / slide direction steering (|pitch_slope_err_st| >= 0.8)
        if compass.pitch_slope_err_st.abs() >= 0.8 {
            let want_up = compass.pitch_slope_err_st > 0.0;
            let tgt_cmd: u8 = if want_up { 0xF1 } else { 0xF2 };
            let opp_cmd: u8 = if want_up { 0xF2 } else { 0xF1 };
            let wn = (cur_g.wt_len as usize).min(8);
            let has_slide = (0..wn).any(|i| cur_g.wt_wave[i] == 0xF1 || cur_g.wt_wave[i] == 0xF2);

            if has_slide {
                for &base_spd in &[0x18i32, 0x38, 0x70] {
                    let spd = p_spd(base_spd);
                    let mut tg = *cur_g;
                    for i in 0..wn {
                        if tg.wt_wave[i] == opp_cmd || tg.wt_wave[i] == tgt_cmd {
                            tg.wt_wave[i] = tgt_cmd;
                            if tg.wt_note[i] > 0 {
                                tg.wt_note[i] = spd;
                            }
                        }
                    }
                    push_pair(tg, *cur_f);

                    // Also try centered base note when flipping slide direction
                    let comp_shift = (-compass.pitch_slope_err_st * 0.45).round() as i32;
                    if comp_shift != 0 {
                        let mut tg2 = tg;
                        for i in 0..wn {
                            let wb = tg2.wt_wave[i];
                            let nb = tg2.wt_note[i];
                            if (0x10..0xF0).contains(&wb) && (wb & 0xF0) != 0x80 && nb != 0x80 {
                                let abs_n = if nb > 0x80 {
                                    (nb & 0x7F) as i32
                                } else {
                                    c_note + nb as i32
                                };
                                tg2.wt_note[i] = 0x80 | ((abs_n + comp_shift).clamp(6, 95) as u8);
                            }
                        }
                        push_pair(tg2, *cur_f);
                    }
                }
            }
            if let Some(t_idx) = (0..wn)
                .find(|&i| (0x10..0xF0).contains(&cur_g.wt_wave[i]) && (cur_g.wt_wave[i] & 0xF0) != 0x80)
            {
                let w0 = cur_g.wt_wave[t_idx];
                let n0_raw = cur_g.wt_note[t_idx];
                let n0_abs = if n0_raw == 0x80 {
                    c_note
                } else if n0_raw > 0x80 {
                    (n0_raw & 0x7F) as i32
                } else {
                    c_note + n0_raw as i32
                };
                for &base_spd in &[0x14i32, 0x30, 0x60] {
                    let spd = p_spd(base_spd);
                    for &off in &[0i32, if want_up { -3 } else { 3 }] {
                        let nb = 0x80 | ((n0_abs + off).clamp(6, 95) as u8);
                        push_pair(
                            make_drum_genome(
                                &[(w0, nb), (tgt_cmd, spd)],
                                cur_g.pt_init,
                                -1,
                                cur_g.ad,
                                cur_g.sr,
                                gt_hr,
                                cur_g.ring_mod_ratio,
                                eff_pitch,
                                ms,
                            ),
                            *cur_f,
                        );
                        push_pair(
                            make_drum_genome(
                                &[(w0, nb), (tgt_cmd, spd), (d_hold, 0x80), (tgt_cmd, 0x00)],
                                cur_g.pt_init,
                                -1,
                                cur_g.ad,
                                cur_g.sr,
                                gt_hr,
                                cur_g.ring_mod_ratio,
                                eff_pitch,
                                ms,
                            ),
                            *cur_f,
                        );
                    }
                }
            }
        }

        // 3. Spectral HF (> 2 kHz) and LF (< 300 Hz) bias filter steering
        if compass.hf_bias_db > 3.5 {
            if cur_f.filt_enabled != 0 && (cur_f.filt_mode & 0x10) != 0 {
                for &delta in &[-16i32, -32, -52] {
                    let mut tf = *cur_f;
                    if tf.filt_env_ticks > 0 {
                        tf.filt_env_start =
                            ((tf.filt_env_start as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    } else {
                        tf.filt_cutoff =
                            ((tf.filt_cutoff as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    }
                    push_pair(*cur_g, tf);
                }
            } else {
                for &cut in &[0x38u8, 0x58, 0x80] {
                    for &res in &[1u8, 5] {
                        push_pair(
                            *cur_g,
                            FilterSpec {
                                filt_enabled: 1,
                                filt_mode: 0x90,
                                filt_cutoff: cut,
                                filt_res: res,
                                filt_voice_mask: 0x07,
                                ..FilterSpec::default()
                            },
                        );
                    }
                }
            }
            if (0x10..0xF0).contains(&cur_g.wt_wave[0]) && (cur_g.wt_wave[0] & 0xF0) != 0x80 {
                let mut tg = *cur_g;
                tg.wt_wave[0] = (tg.wt_wave[0] & 0x0F) | 0x10;
                push_pair(tg, *cur_f);
            }
        } else if compass.hf_bias_db < -3.5 {
            if cur_f.filt_enabled != 0 {
                for &delta in &[16i32, 32, 56] {
                    let mut tf = *cur_f;
                    if tf.filt_env_ticks > 0 {
                        tf.filt_env_start =
                            ((tf.filt_env_start as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    } else {
                        tf.filt_cutoff =
                            ((tf.filt_cutoff as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    }
                    push_pair(*cur_g, tf);
                }
                push_pair(*cur_g, FilterSpec::default());
            }
            if (0x10..0xF0).contains(&cur_g.wt_wave[0]) && (cur_g.wt_wave[0] & 0xF0) != 0x80 {
                for &w_hi in &[0x50u8, 0x20u8] {
                    let mut tg = *cur_g;
                    tg.wt_wave[0] = (tg.wt_wave[0] & 0x0F) | w_hi;
                    push_pair(tg, *cur_f);
                }
            }
        }

        if compass.lf_bias_db > 3.5 {
            if cur_f.filt_enabled != 0 && (cur_f.filt_mode & 0x60) != 0 {
                for &delta in &[16i32, 32] {
                    let mut tf = *cur_f;
                    if tf.filt_env_ticks > 0 {
                        tf.filt_env_start =
                            ((tf.filt_env_start as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    } else {
                        tf.filt_cutoff =
                            ((tf.filt_cutoff as i32) + delta).clamp(cut_floor, 0xFF) as u8;
                    }
                    push_pair(*cur_g, tf);
                }
            } else {
                for &cut in &[0x28u8, 0x44, 0x64] {
                    push_pair(
                        *cur_g,
                        FilterSpec {
                            filt_enabled: 1,
                            filt_mode: 0xC0,
                            filt_cutoff: cut,
                            filt_res: 2,
                            filt_voice_mask: 0x07,
                            ..FilterSpec::default()
                        },
                    );
                }
            }
        }

        // 4. Temporal early / tail envelope bias steering
        let a_cur = (cur_g.ad >> 4) as i32;
        let d_cur = (cur_g.ad & 0x0F) as i32;
        let s_cur = ((cur_g.sr >> 4) & 0x0F) as i32;
        let r_cur = (cur_g.sr & 0x0F) as i32;
        if compass.early_bias_db > 4.0 {
            for &da in &[1i32, 2, 3] {
                let mut tg = *cur_g;
                tg.ad = (((a_cur + da).clamp(0, 8) as u8) << 4) | (d_cur as u8);
                push_pair(tg, *cur_f);
            }
            for &dd in &[-1i32, -2] {
                let mut tg = *cur_g;
                tg.ad = ((a_cur as u8) << 4) | ((d_cur + dd).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
        } else if compass.early_bias_db < -4.0 && a_cur > 0 {
            for a_new in [0i32, (a_cur - 1).max(0), (a_cur - 2).max(0)] {
                let mut tg = *cur_g;
                tg.ad = ((a_new as u8) << 4) | (d_cur as u8);
                push_pair(tg, *cur_f);
            }
        }
        if compass.tail_bias_db > 4.0 {
            for s_new in [0i32, (s_cur - 3).max(0)] {
                for &dr in &[0i32, -1, -2] {
                    let mut tg = *cur_g;
                    tg.sr = ((s_new as u8) << 4) | ((r_cur + dr).clamp(0, 15) as u8);
                    push_pair(tg, *cur_f);
                }
            }
            for &dd in &[-1i32, -2] {
                let mut tg = *cur_g;
                tg.ad = ((a_cur as u8) << 4) | ((d_cur + dd).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
        } else if compass.tail_bias_db < -4.0 {
            for &dd in &[1i32, 2] {
                let mut tg = *cur_g;
                tg.ad = ((a_cur as u8) << 4) | ((d_cur + dd).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
            for &dr in &[1i32, 2] {
                let mut tg = *cur_g;
                tg.sr = ((s_cur as u8) << 4) | ((r_cur + dr).clamp(0, 15) as u8);
                push_pair(tg, *cur_f);
            }
        }

        if cands.is_empty() {
            break;
        }
        let eval_pair = |&(ref tg, ref tf): &(SidGenome, FilterSpec)| {
            let tf_opt = (tf.filt_enabled != 0).then_some(tf);
            eval_drum_dual_gate(
                tg, tf_opt, eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
            )
        };
        let losses: Vec<f32> = if use_par {
            cands.par_iter().map(eval_pair).collect()
        } else {
            cands.iter().map(eval_pair).collect()
        };
        let mut iter_best = *cur_loss;
        let mut best_pair: Option<(SidGenome, FilterSpec)> = None;
        for (lv, pair) in losses.into_iter().zip(cands.into_iter()) {
            if lv < iter_best - 1e-4 {
                iter_best = lv;
                best_pair = Some(pair);
            }
        }
        if let Some((bg, bf)) = best_pair {
            *cur_g = bg;
            *cur_f = bf;
            *cur_loss = iter_best;
            any_improved = true;
        } else {
            break;
        }
    }

    if any_improved {
        polish_drum_filtered_pair(
            cur_g,
            cur_f,
            cur_loss,
            eff_pitch,
            ms,
            gate_long,
            gate_short,
            n_target,
            ref_feat,
            renderer,
            use_par,
            true,
        );
        if cur_f.filt_enabled != 0 {
            let dry_check = eval_drum_dual_gate(
                cur_g, None, eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer,
            );
            if *cur_loss > dry_check - 0.02 {
                *cur_f = FilterSpec::default();
                *cur_loss = dry_check;
            }
        }
        sanitize_drum_genome(cur_g, eff_pitch, ms);
    }
}

#[allow(clippy::too_many_arguments)]
fn polish_drum_filtered_pair(
    best_fg: &mut SidGenome,
    best_ff: &mut FilterSpec,
    best_fl: &mut f32,
    eff_pitch: i32,
    ms: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
    allow_attack: bool,
) {
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);

    if best_ff.filt_enabled != 0 {
        sanitize_drum_filter(best_ff);
        let same_gate = drum_dual_gate_identical(best_fg, gate_long, gate_short);
        let (dry_long, nf_long, t0_long, _) = renderer.synthesize_prefilter_dry_with_len_ex(
            best_fg,
            eff_pitch,
            gate_long,
            1.0,
            1,
            true,
            aa_decim,
            Some(target_sec + 0.025),
        );
        let (dry_short, nf_short, t0_short, _) = if same_gate {
            (Vec::new(), 0, false, 0.0)
        } else {
            renderer.synthesize_prefilter_dry_with_len_ex(
                best_fg,
                eff_pitch,
                gate_short,
                1.0,
                1,
                true,
                aa_decim,
                Some(target_sec + 0.025),
            )
        };
        let eval_filter_cached = |fspec: &FilterSpec| -> f32 {
            let mut wl = renderer.apply_filter_to_dry_ex(
                &dry_long,
                nf_long,
                t0_long,
                Some(fspec),
                best_fg.role_ch,
                true,
                aa_decim,
                eff_pitch,
            );
            if wl.len() > n_target {
                wl.truncate(n_target);
            } else if wl.len() < n_target {
                wl.resize(n_target, 0.0);
            }
            let fl_long = compute_drum_patch_loss(
                ref_feat,
                &compute_drum_audio_features(&wl, renderer.sr),
                Some(best_fg),
            );
            if same_gate {
                return fl_long;
            }
            let mut ws = renderer.apply_filter_to_dry_ex(
                &dry_short,
                nf_short,
                t0_short,
                Some(fspec),
                best_fg.role_ch,
                true,
                aa_decim,
                eff_pitch,
            );
            if ws.len() > n_target {
                ws.truncate(n_target);
            } else if ws.len() < n_target {
                ws.resize(n_target, 0.0);
            }
            let fl_short = compute_drum_patch_loss(
                ref_feat,
                &compute_drum_audio_features(&ws, renderer.sr),
                Some(best_fg),
            );
            DRUM_GATE_LONG_W * fl_long + DRUM_GATE_SHORT_W * fl_short
        };
        let eval_filter_batch = |cands: &[FilterSpec]| -> Vec<f32> {
            if use_par {
                cands.par_iter().map(eval_filter_cached).collect()
            } else {
                cands.iter().map(eval_filter_cached).collect()
            }
        };

        for step in [16i32, 8, 4, 2] {
            let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                .iter()
                .filter_map(|&k| {
                    let mut f = *best_ff;
                    if f.filt_env_ticks > 0 {
                        f.filt_env_start =
                            ((f.filt_env_start as i32) + k * step).clamp(0x04, 0xFF) as u8;
                    } else {
                        f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                    }
                    sanitize_drum_filter(&mut f);
                    (f != *best_ff).then_some(f)
                })
                .collect();
            if !cut_cands.is_empty() {
                for (lv, fspec) in eval_filter_batch(&cut_cands)
                    .into_iter()
                    .zip(cut_cands.into_iter())
                {
                    if lv < *best_fl {
                        *best_fl = lv;
                        *best_ff = fspec;
                    }
                }
            }
        }

        let cur_res = best_ff.filt_res;
        let res_cands: Vec<FilterSpec> = (0u8..=15u8)
            .filter(|&r| r != cur_res)
            .map(|r| {
                let mut f = *best_ff;
                f.filt_res = r;
                sanitize_drum_filter(&mut f);
                f
            })
            .collect();
        if !res_cands.is_empty() {
            for (lv, fspec) in eval_filter_batch(&res_cands)
                .into_iter()
                .zip(res_cands.into_iter())
            {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_ff = fspec;
                }
            }
        }

        if best_ff.filt_env_ticks > 0 {
            for step in [24i32, 12, 6] {
                let env_start_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                    .iter()
                    .filter_map(|&k| {
                        let mut f = *best_ff;
                        f.filt_env_start =
                            ((f.filt_env_start as i32) + k * step).clamp(0x04, 0xFF) as u8;
                        sanitize_drum_filter(&mut f);
                        (f != *best_ff).then_some(f)
                    })
                    .collect();
                if !env_start_cands.is_empty() {
                    for (lv, fspec) in eval_filter_batch(&env_start_cands)
                        .into_iter()
                        .zip(env_start_cands.into_iter())
                    {
                        if lv < *best_fl {
                            *best_fl = lv;
                            *best_ff = fspec;
                        }
                    }
                }
            }

            let cur_step = best_ff.filt_env_step;
            let step_cands: Vec<FilterSpec> =
                [-16i8, -14, -12, -10, -8, -6, -4, -2, 2, 4, 6, 8, 10, 12, 14, 16]
                    .iter()
                    .copied()
                    .filter(|&st| st != cur_step)
                    .map(|st| {
                        let mut f = *best_ff;
                        f.filt_env_step = st;
                        sanitize_drum_filter(&mut f);
                        f
                    })
                    .collect();
            if !step_cands.is_empty() {
                for (lv, fspec) in eval_filter_batch(&step_cands)
                    .into_iter()
                    .zip(step_cands.into_iter())
                {
                    if lv < *best_fl {
                        *best_fl = lv;
                        *best_ff = fspec;
                    }
                }
            }

            let cur_ticks = best_ff.filt_env_ticks;
            let tick_cands: Vec<FilterSpec> = [3u8, 5, 7, 9, 12, 16]
                .iter()
                .copied()
                .filter(|&tk| tk != cur_ticks)
                .map(|tk| {
                    let mut f = *best_ff;
                    f.filt_env_ticks = tk;
                    sanitize_drum_filter(&mut f);
                    f
                })
                .collect();
            if !tick_cands.is_empty() {
                for (lv, fspec) in eval_filter_batch(&tick_cands)
                    .into_iter()
                    .zip(tick_cands.into_iter())
                {
                    if lv < *best_fl {
                        *best_fl = lv;
                        *best_ff = fspec;
                    }
                }
            }
        }
    }

    let f_opt = if best_ff.filt_enabled != 0 {
        Some(*best_ff)
    } else {
        None
    };

    if allow_attack {
        let cur_a = (best_fg.ad >> 4) & 0x0F;
        let base_d = best_fg.ad & 0x0F;
        let a_cands: Vec<SidGenome> = (0..=8u8)
            .filter(|&a_try| a_try != cur_a)
            .map(|a_try| {
                let mut tg = *best_fg;
                tg.ad = (a_try << 4) | base_d;
                tg
            })
            .collect();
        if !a_cands.is_empty() {
            for (lv, tg) in eval_drum_cands(
                &a_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
            )
            .into_iter()
            .zip(a_cands.into_iter())
            {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_fg = tg;
                }
            }
        }
    }

    let base_a = best_fg.ad & 0xF0;
    let cur_d = best_fg.ad & 0x0F;
    let d_cands: Vec<SidGenome> = (0..=15u8)
        .filter(|&d_try| d_try != cur_d)
        .map(|d_try| {
            let mut tg = *best_fg;
            tg.ad = base_a | d_try;
            tg
        })
        .collect();
    if !d_cands.is_empty() {
        for (lv, tg) in eval_drum_cands(
            &d_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
        )
        .into_iter()
        .zip(d_cands.into_iter())
        {
            if lv < *best_fl {
                *best_fl = lv;
                *best_fg = tg;
            }
        }
    }

    let base_r = best_fg.sr & 0x0F;
    let cur_s = (best_fg.sr >> 4) & 0x0F;
    let s_cands: Vec<SidGenome> = (0..=15u8)
        .filter(|&s_try| s_try != cur_s)
        .map(|s_try| {
            let mut tg = *best_fg;
            tg.sr = (s_try << 4) | base_r;
            tg
        })
        .collect();
    if !s_cands.is_empty() {
        for (lv, tg) in eval_drum_cands(
            &s_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
        )
        .into_iter()
        .zip(s_cands.into_iter())
        {
            if lv < *best_fl {
                *best_fl = lv;
                *best_fg = tg;
            }
        }
    }

    let base_s = (best_fg.sr >> 4) & 0x0F;
    let cur_r = best_fg.sr & 0x0F;
    let r_cands: Vec<SidGenome> = (0..=15u8)
        .filter(|&r_try| r_try != cur_r)
        .map(|r_try| {
            let mut tg = *best_fg;
            tg.sr = (base_s << 4) | r_try;
            tg
        })
        .collect();
    if !r_cands.is_empty() {
        for (lv, tg) in eval_drum_cands(
            &r_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
        )
        .into_iter()
        .zip(r_cands.into_iter())
        {
            if lv < *best_fl {
                *best_fl = lv;
                *best_fg = tg;
            }
        }
    }

    if genome_uses_pulse(best_fg) {
        for step in [96i32, 32] {
            let pw_cands: Vec<SidGenome> = [-2i32, -1, 1, 2]
                .iter()
                .filter_map(|&k| {
                    let mut tg = *best_fg;
                    tg.pt_init = ((tg.pt_init as i32) + k * step).clamp(0x0018, 0x0FC0) as u16;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    (tg.pt_init != best_fg.pt_init).then_some(tg)
                })
                .collect();
            if !pw_cands.is_empty() {
                for (lv, tg) in eval_drum_cands(
                    &pw_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
                )
                .into_iter()
                .zip(pw_cands.into_iter())
                {
                    if lv < *best_fl {
                        *best_fl = lv;
                        *best_fg = tg;
                    }
                }
            }
        }
    }

    // Also polish WT notes, waveforms (incl. 8580 combo waves), and filter mode
    let wn = (best_fg.wt_len as usize).min(16);
    for row_i in 0..wn {
        let wb = best_fg.wt_wave[row_i];
        let nb = best_fg.wt_note[row_i];
        if (0x10..0xF0).contains(&wb) {
            if nb != 0x80 {
                let note_cands: Vec<SidGenome> = [-4i32, -2, -1, 1, 2, 4]
                    .iter()
                    .filter_map(|&dn| {
                        let mut tg = *best_fg;
                        if nb > 0x80 {
                            tg.wt_note[row_i] = 0x80 | (((nb & 0x7F) as i32 + dn).clamp(6, 95) as u8);
                        } else {
                            tg.wt_note[row_i] = (nb as i32 + dn).clamp(0, 36) as u8;
                        }
                        sanitize_drum_genome(&mut tg, eff_pitch, ms);
                        (tg != *best_fg).then_some(tg)
                    })
                    .collect();
                if !note_cands.is_empty() {
                    for (lv, tg) in eval_drum_cands(
                        &note_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
                    )
                    .into_iter()
                    .zip(note_cands.into_iter())
                    {
                        if lv < *best_fl {
                            *best_fl = lv;
                            *best_fg = tg;
                        }
                    }
                }
            }
            let wave_cands: Vec<SidGenome> = [0x11u8, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81, 0x15, 0x55, 0x35, 0x17, 0x57]
                .iter()
                .filter(|&&w| w != wb)
                .map(|&w| {
                    let mut tg = *best_fg;
                    tg.wt_wave[row_i] = w;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for (lv, tg) in eval_drum_cands(
                &wave_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
            )
            .into_iter()
            .zip(wave_cands.into_iter())
            {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_fg = tg;
                }
            }
        }
    }
    if best_ff.filt_enabled != 0 {
        let mode_cands: Vec<FilterSpec> = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0]
            .iter()
            .filter(|&&m| m != best_ff.filt_mode)
            .map(|&m| {
                let mut f = *best_ff;
                f.filt_mode = m;
                sanitize_drum_filter(&mut f);
                f
            })
            .collect();
        if !mode_cands.is_empty() {
            let same_gate = drum_dual_gate_identical(best_fg, gate_long, gate_short);
            let (dry_long, nf_long, t0_long, _) = renderer.synthesize_prefilter_dry_with_len_ex(
                best_fg,
                eff_pitch,
                gate_long,
                1.0,
                1,
                true,
                aa_decim,
                Some(target_sec + 0.025),
            );
            let (dry_short, nf_short, t0_short, _) = if same_gate {
                (Vec::new(), 0, false, 0.0)
            } else {
                renderer.synthesize_prefilter_dry_with_len_ex(
                    best_fg,
                    eff_pitch,
                    gate_short,
                    1.0,
                    1,
                    true,
                    aa_decim,
                    Some(target_sec + 0.025),
                )
            };
            let eval_mode = |f: &FilterSpec| -> f32 {
                let mut wl = renderer.apply_filter_to_dry_ex(
                    &dry_long,
                    nf_long,
                    t0_long,
                    Some(f),
                    best_fg.role_ch,
                    true,
                    aa_decim,
                    eff_pitch,
                );
                if wl.len() > n_target {
                    wl.truncate(n_target);
                } else if wl.len() < n_target {
                    wl.resize(n_target, 0.0);
                }
                let fl_long = compute_drum_patch_loss(
                    ref_feat,
                    &compute_drum_audio_features(&wl, renderer.sr),
                    Some(best_fg),
                );
                if same_gate {
                    return fl_long;
                }
                let mut ws = renderer.apply_filter_to_dry_ex(
                    &dry_short,
                    nf_short,
                    t0_short,
                    Some(f),
                    best_fg.role_ch,
                    true,
                    aa_decim,
                    eff_pitch,
                );
                if ws.len() > n_target {
                    ws.truncate(n_target);
                } else if ws.len() < n_target {
                    ws.resize(n_target, 0.0);
                }
                let fl_short = compute_drum_patch_loss(
                    ref_feat,
                    &compute_drum_audio_features(&ws, renderer.sr),
                    Some(best_fg),
                );
                DRUM_GATE_LONG_W * fl_long + DRUM_GATE_SHORT_W * fl_short
            };
            let mode_losses: Vec<f32> = if use_par {
                mode_cands.par_iter().map(eval_mode).collect()
            } else {
                mode_cands.iter().map(eval_mode).collect()
            };
            for (lv, f) in mode_losses.into_iter().zip(mode_cands.into_iter()) {
                if lv < *best_fl {
                    *best_fl = lv;
                    *best_ff = f;
                }
            }
        }
    }

    if genome_uses_mod_flag(best_fg) {
        let rm_cands: Vec<SidGenome> = [-8i32, -5, -3, -2, -1, 1, 2, 3, 5, 8]
            .iter()
            .map(|&cstep| {
                let mut tg = *best_fg;
                tg.ring_mod_ratio =
                    (tg.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 14.0);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                tg
            })
            .collect();
        for (lv, tg) in eval_drum_cands(
            &rm_cands, f_opt.as_ref(), eff_pitch, gate_long, gate_short, n_target, ref_feat, renderer, use_par,
        )
        .into_iter()
        .zip(rm_cands.into_iter())
        {
            if lv < *best_fl {
                *best_fl = lv;
                *best_fg = tg;
            }
        }
    }

    sanitize_drum_genome(best_fg, eff_pitch, ms);
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_patch_ex(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    enable_filter: bool,
) -> (SidGenome, FilterSpec, f32, f32) {
    optimize_drum_patch_internal(
        ref_wav,
        sample,
        seed_genome,
        iterations,
        task_seed,
        sample_rate,
        is_6581,
        multispeed,
        enable_filter,
    )
}
