use crate::autotune::eval::{
    build_gpu_note_job_with_filter, clear_vibrato, eval_layer_against_fixed,
    is_pitched_tonal_layer, max_rendered_note_frames, render_layer_wavs_with_peak,
    strip_ringmod_sync_bits, sync_vibrato_from_primary, try_eval_cross_sid_mix_batches_cuda,
    try_render_note_jobs_cuda,
};
use crate::autotune::seeds::{clamp_cmd_setsr_invariant, set_wt_rows_with_loop};
use super::*;

pub(super) fn propose_joint_layer_mutation<const K: usize>(
    cur_layers: &[CrossSidLayerSpec; K],
    rng: &mut SmallRng,
    ms: i32,
    min_pitch: i32,
    max_pitch: i32,
    max_note_frames: i32,
) -> Option<(usize, CrossSidLayerSpec, bool, Vec<usize>)> {
    let k = rng.random_range(0..K);
    let orig = cur_layers[k];
    let mut cand = orig;
    let mut m_kind = rng.random_range(0..100);

    if (58..70).contains(&m_kind) && !genome_uses_pulse(&cand.genome) {
        m_kind = if rng.random_bool(0.6) { 25 } else { 90 };
    }
    if (70..82).contains(&m_kind) && k == 0 {
        m_kind = if rng.random_bool(0.5) { 88 } else { 25 };
    }

    if m_kind < 18 {
        let a = ((cand.genome.ad >> 4) & 0x0F) as i32;
        let d = (cand.genome.ad & 0x0F) as i32;
        let s = ((cand.genome.sr >> 4) & 0x0F) as i32;
        let r = (cand.genome.sr & 0x0F) as i32;
        match rng.random_range(0..5) {
            0 => {
                let da = rng.random_range(-3..=3);
                let na = (a + da).clamp(0, 15) as u8;
                cand.genome.ad = (na << 4) | (d as u8);
            }
            1 => {
                let dd = rng.random_range(-4..=4);
                let nd = (d + dd).clamp(0, 15) as u8;
                cand.genome.ad = ((a as u8) << 4) | nd;
            }
            2 => {
                let ds = rng.random_range(-4..=4);
                let ns = (s + ds).clamp(0, 15) as u8;
                cand.genome.sr = (ns << 4) | (r as u8);
            }
            3 => {
                let dr = rng.random_range(-3..=3);
                let nr = (r + dr).clamp(0, 15) as u8;
                cand.genome.sr = ((s as u8) << 4) | nr;
            }
            _ => {
                if k > 0 && rng.random_bool(0.4) {
                    let nd = rng.random_range(2..=7) as u8;
                    cand.genome.ad = nd;
                    cand.genome.sr = nd.min(6);
                } else {
                    let nd = rng.random_range(3..=10) as u8;
                    let ns = rng.random_range(6..=15) as u8;
                    cand.genome.ad = ((a.min(6) as u8) << 4) | nd;
                    cand.genome.sr = (ns << 4) | (r as u8);
                }
            }
        }
        enforce_nohr_noise_invariant(&mut cand.genome, ms);
        clamp_cmd_setsr_invariant(&mut cand.genome);
    } else if m_kind < 42 {
        cand.filter.filt_voice_mask = 0x07;
        if cand.filter.filt_enabled == 0 {
            cand.filter.filt_enabled = 1;
            let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
            cand.filter.filt_mode = modes[rng.random_range(0..modes.len())];
            cand.filter.filt_cutoff = rng.random_range(0x10..=0xB8);
            cand.filter.filt_res = rng.random_range(1..=12);
        } else {
            let f_act = rng.random_range(0..100);
            if f_act < 8 {
                cand.filter.filt_enabled = 0;
            } else if f_act < 24 {
                let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
                cand.filter.filt_mode = modes[rng.random_range(0..modes.len())];
            } else if f_act < 56 {
                let dc = rng.random_range(-24i32..=24);
                cand.filter.filt_cutoff =
                    ((cand.filter.filt_cutoff as i32) + dc).clamp(0x10, 0xF4) as u8;
            } else if f_act < 72 {
                let kt = cand.filter.filt_res & 0xF0;
                let new_res = rng.random_range(0..=15);
                cand.filter.filt_res = kt | (new_res & 0x0F);
            } else if cand.filter.filt_lfo_speed == 0 && rng.random_bool(0.15) {
                cand.filter.filt_lfo_ticks = rng.random_range(6..=16);
                cand.filter.filt_lfo_speed = rng.random_range(2..=6);
            } else if cand.filter.filt_stage2_delay == 0 && rng.random_bool(0.15) {
                let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
                cand.filter.filt_stage2_delay = rng.random_range(1u8..=3u8);
                cand.filter.filt_stage2_mode = modes[rng.random_range(0..modes.len())];
                cand.filter.filt_stage2_cutoff = rng.random_range(0x28u8..=0xC0u8);
                cand.filter.filt_stage2_res_mask = (rng.random_range(2u8..=10u8) << 4) | 0x07;
            } else if cand.filter.filt_env_ticks > 0 && rng.random_bool(0.20) {
                cand.filter.filt_env_ticks = 0;
                cand.filter.filt_env_start = 0;
                cand.filter.filt_env_step = 0;
            } else if rng.random_bool(0.35) {
                let starts = [0x18u8, 0x28, 0x38];
                let st_c = starts[rng.random_range(0..starts.len())];
                let ticks = rng.random_range(10..=24);
                let step = rng.random_range(3i8..=10);
                cand.filter.filt_env_start = st_c;
                cand.filter.filt_env_ticks = ticks;
                cand.filter.filt_env_step = step;
                cand.filter.filt_cutoff =
                    ((st_c as i32) + (ticks as i32) * (step as i32)).clamp(0x18, 0xE8) as u8;
            } else {
                let starts = [0x90u8, 0xB0, 0xC8, 0xD8, 0xE8];
                let st_c = starts[rng.random_range(0..starts.len())];
                let ticks = rng.random_range(6..=24);
                let step = rng.random_range(-13i8..=-3);
                cand.filter.filt_env_start = st_c;
                cand.filter.filt_env_ticks = ticks;
                cand.filter.filt_env_step = step;
                cand.filter.filt_cutoff =
                    ((st_c as i32) + (ticks as i32) * (step as i32)).clamp(0x04, 0xFF) as u8;
            }
        }
    } else if m_kind < 58 {
        if k == 0 {
            if cand.genome.wt_len == 1 {
                let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
                cand.genome.wt_wave[0] = waves[rng.random_range(0..waves.len())];
                cand.genome.wt_note[0] = 0x00;
            } else {
                let n = (cand.genome.wt_len as usize).min(16);
                let wave_rows: Vec<usize> = (0..n)
                    .filter(|&i| (0x10..0xF0).contains(&cand.genome.wt_wave[i]))
                    .collect();
                if !wave_rows.is_empty() {
                    let idx = wave_rows[rng.random_range(0..wave_rows.len())];
                    let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
                    cand.genome.wt_wave[idx] = waves[rng.random_range(0..waves.len())];
                }
            }
        } else {
            // Secondary Cross-SID layers allocate 1 voice on SID 2/3 (no dedicated Voice-3 modulator),
            // so keep secondary waveforms RingMod/Sync-free to match final export invariants.
            let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81];
            let ms_scale = if ms == 0 { 0.5f64 } else { ms.max(1) as f64 };
            let wn = (cand.genome.wt_len as usize).min(16);
            let mut first_active = 0usize;
            while first_active + 1 < wn
                && (cand.genome.wt_wave[first_active] == 0x00
                    || (cand.genome.wt_wave[first_active] <= 0x0F
                        && cand.genome.wt_note[first_active] == 0x80))
            {
                first_active += 1;
            }
            if wn > 1 && rng.random_bool(0.55) {
                // Evolve existing multi-row WT in place (preserving leading delay rows).
                let idx = rng.random_range(first_active..wn);
                let wb = cand.genome.wt_wave[idx];
                if (0x10..0xF0).contains(&wb) {
                    if rng.random_bool(0.55) {
                        let nw = waves[rng.random_range(0..waves.len())];
                        cand.genome.wt_wave[idx] = nw;
                        if nw == 0x81 && cand.genome.wt_note[idx] < 0x80 {
                            cand.genome.wt_note[idx] = [0x80 | 48, 0x80 | 58, 0x80 | 68][rng.random_range(0..3)];
                        } else if nw != 0x81 && cand.genome.wt_note[idx] >= 0x80 {
                            cand.genome.wt_note[idx] = 0x00;
                        }
                    } else if (wb & 0x80) == 0 {
                        let base_semis = (cand.detune_cents / 100.0).round() as i32;
                        let n_opts = [0x00u8, 0x0C, 0x13, 0x18, 0x1C];
                        let mut valid = [0x00u8; 5];
                        let mut n_v = 0usize;
                        for &no in &n_opts {
                            if (max_pitch + base_semis + (no as i32)) <= 107 {
                                valid[n_v] = no;
                                n_v += 1;
                            }
                        }
                        if n_v > 0 {
                            cand.genome.wt_note[idx] = valid[rng.random_range(0..n_v)];
                        }
                    } else {
                        cand.genome.wt_note[idx] = [0x00u8, 0x80 | 48, 0x80 | 58, 0x80 | 68][rng.random_range(0..4)];
                    }
                } else if (1..=0x0F).contains(&wb) && cand.genome.wt_note[idx] == 0x80 {
                    cand.genome.wt_wave[idx] = ((rng.random_range(1u8..=6u8) as f64 * ms_scale).round() as i32).clamp(1, 0x0F) as u8;
                } else if wb == 0xF6 {
                    let s_low = rng.random_range(0u8..=8u8);
                    let r_k = cand.genome.sr & 0x0F;
                    cand.genome.wt_note[idx] = (s_low << 4) | r_k;
                }
            } else {
                let w = waves[rng.random_range(0..waves.len())];
                let n_off = if w == 0x81 {
                    let n_opts = [0x00u8, 0x80 | 48, 0x80 | 58, 0x80 | 68];
                    n_opts[rng.random_range(0..n_opts.len())]
                } else {
                    let base_semis = (cand.detune_cents / 100.0).round() as i32;
                    let n_opts = [0x00u8, 0x0C, 0x13, 0x18, 0x1C];
                    let mut valid = [0x00u8; 5];
                    let mut n_v = 0usize;
                    for &no in &n_opts {
                        if (max_pitch + base_semis + (no as i32)) <= 107 {
                            valid[n_v] = no;
                            n_v += 1;
                        }
                    }
                    if n_v > 0 { valid[rng.random_range(0..n_v)] } else { 0x00u8 }
                };
                // Preserve any leading silent delay rows (0..3 frames) when replacing the active body.
                let mut prefix: Vec<(u8, u8)> = (0..first_active)
                    .map(|i| (cand.genome.wt_wave[i], cand.genome.wt_note[i]))
                    .collect();
                let d_ticks = ((rng.random_range(1u8..=3u8) as f64 * ms_scale).round() as i32).clamp(1, 0x0F) as u8;
                match rng.random_range(0..10u8) {
                    0 | 1 => {
                        // Multi-row WT with 0xF6 decay knee on Layer 2/3
                        let s_low = rng.random_range(0u8..=6u8);
                        let r_k = cand.genome.sr & 0x0F;
                        prefix.extend_from_slice(&[(w, n_off), (d_ticks, 0x80), (0xF6, (s_low << 4) | r_k)]);
                    }
                    2 => {
                        // Noise transient attack -> sustained body wave
                        let n_atk = [0x80 | 48, 0x80 | 58, 0x80 | 68][rng.random_range(0..3)];
                        let body_w = waves[rng.random_range(0..7)];
                        let body_n = if w == 0x81 { 0x00 } else { n_off };
                        prefix.extend_from_slice(&[(0x81, n_atk), (body_w, body_n)]);
                    }
                    3 => {
                        // Bright transient wave -> delay -> softer body wave
                        let atk_w = waves[rng.random_range(0..7)];
                        let atk_n = if w == 0x81 { 0x00 } else { n_off };
                        prefix.extend_from_slice(&[(atk_w, atk_n), (d_ticks, 0x80), (w, n_off)]);
                    }
                    _ => {
                        prefix.push((w, n_off));
                    }
                }
                set_wt_rows_with_loop(&mut cand.genome, &prefix, -1);
                if w == 0x81 {
                    clear_vibrato(&mut cand.genome);
                } else if cur_layers[0].genome.has_vib != 0
                    && orig.genome.has_vib == cur_layers[0].genome.has_vib
                {
                    sync_vibrato_from_primary(&mut cand.genome, &cur_layers[0].genome);
                }
            }
        }
        sanitize_pulsetable(&mut cand.genome);
        enforce_nohr_noise_invariant(&mut cand.genome, ms);
        clamp_cmd_setsr_invariant(&mut cand.genome);
    } else if m_kind < 70 {
        if rng.random_bool(0.30) {
            cand.genome.pt_att_ticks = rng.random_range(0u8..=10u8);
            cand.genome.pt_att_delta = rng.random_range(-28i8..=28i8);
        } else {
            let dp = rng.random_range(-160i32..=160);
            cand.genome.pt_init = ((cand.genome.pt_init as i32) + dp).clamp(0x0080, 0x08C0) as u16;
        }
        if rng.random_bool(0.35) {
            let spds = [0u8, 2, 4, 6, 8, 12];
            let sp = spds[rng.random_range(0..spds.len())];
            cand.genome.pt_lfo_speed = sp;
            if sp > 0 && cand.genome.pt_lfo_ticks == 0 {
                cand.genome.pt_lfo_ticks = 28;
            }
        }
        sanitize_pulsetable(&mut cand.genome);
    } else if m_kind < 82 {
        let base_semi = (cand.detune_cents / 100.0).round() * 100.0;
        let micro = (cand.detune_cents - base_semi).clamp(-12.0, 12.0);
        if is_pitched_tonal_layer(&cand.genome) && rng.random_bool(0.35) {
            const BASE_SEMIS: [f32; 6] = [0.0, -1200.0, 1200.0, 1900.0, 2400.0, 2800.0];
            let wt_max = max_wt_rel_semis(&cand.genome);
            let mut choices: [f32; 6] = [0.0; 6];
            let mut n_ch = 0usize;
            for &b in &BASE_SEMIS {
                let b_st = (b / 100.0).round() as i32;
                if (b - base_semi).abs() > 1.0
                    && (min_pitch + b_st) >= 12
                    && (max_pitch + b_st + wt_max) <= 107
                {
                    choices[n_ch] = b;
                    n_ch += 1;
                }
            }
            if n_ch > 0 {
                let new_base = choices[rng.random_range(0..n_ch)];
                cand.detune_cents = new_base + micro;
            }
        } else if rng.random_bool(0.5) {
            let grid = [-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0];
            cand.detune_cents = base_semi + grid[rng.random_range(0..grid.len())];
        } else {
            let dd = rng.random_range(-4.0f32..=4.0);
            cand.detune_cents = base_semi + (micro + dd).clamp(-12.0, 12.0);
        }
    } else if m_kind >= 94
        && k > 0
        && cur_layers[0].genome.has_vib != 0
        && is_pitched_tonal_layer(&cand.genome)
    {
        let primary = &cur_layers[0].genome;
        let is_synced = cand.genome.has_vib == primary.has_vib
            && cand.genome.vibdelay == primary.vibdelay
            && cand.genome.vib_cmp == primary.vib_cmp
            && cand.genome.vib_shift == primary.vib_shift;
        let target_state = if cand.genome.has_vib == 0 {
            if rng.random_bool(0.5) { 0u8 } else { 1u8 }
        } else if is_synced {
            if rng.random_bool(0.5) { 1u8 } else { 2u8 }
        } else {
            rng.random_range(0u8..3u8)
        };
        match target_state {
            0 => sync_vibrato_from_primary(&mut cand.genome, primary),
            1 => {
                sync_vibrato_from_primary(&mut cand.genome, primary);
                let ms_scale = ms.max(1);
                let max_vd = max_note_frames.clamp(1, 220);
                let offsets = [2i32, 4, 6];
                let offset = offsets[rng.random_range(0..offsets.len())] * ms_scale;
                let next_vd = ((primary.vibdelay as i32) + offset).clamp(1, max_vd);
                cand.genome.vibdelay = next_vd as u8;
                if rng.random_bool(0.5) {
                    let (vc, vs) = super::eval::perturb_physical_vibrato(rng, cand.genome.vib_cmp, cand.genome.vib_shift, ms);
                    cand.genome.vib_cmp = vc;
                    cand.genome.vib_shift = vs;
                }
            }
            _ => clear_vibrato(&mut cand.genome),
        }
    } else if m_kind >= 94 && k == 0 && orig.genome.has_vib != 0 {
        let ms_scale = ms.max(1);
        if rng.random_bool(0.35) {
            let max_vd = (60 * ms_scale).min(max_note_frames).clamp(1, 220);
            let dd = rng.random_range(-6i32..=6) * ms_scale;
            cand.genome.vibdelay = ((cand.genome.vibdelay as i32) + dd).clamp(1, max_vd) as u8;
        } else {
            let (vc, vs) = super::eval::perturb_physical_vibrato(rng, cand.genome.vib_cmp, cand.genome.vib_shift, ms);
            cand.genome.vib_cmp = vc;
            cand.genome.vib_shift = vs;
        }
    } else {
        let dv = rng.random_range(-4i32..=4);
        cand.vol = ((cand.vol as i32) + dv).clamp(1, 15) as u8;
    }

    if k > 0 {
        strip_ringmod_sync_bits(&mut cand.genome);
    }

    let synth_changed = cand.genome != orig.genome
        || cand.filter != orig.filter
        || (cand.detune_cents - orig.detune_cents).abs() > 1e-4;
    if !synth_changed && cand.vol == orig.vol {
        return None;
    }

    let k0_vib_changed = k == 0
        && (cand.genome.has_vib != orig.genome.has_vib
            || cand.genome.vibdelay != orig.genome.vibdelay
            || cand.genome.vib_cmp != orig.genome.vib_cmp
            || cand.genome.vib_shift != orig.genome.vib_shift);
    let synced_followers: Vec<usize> = if k0_vib_changed && orig.genome.has_vib != 0 {
        (1..K)
            .filter(|&j| {
                is_pitched_tonal_layer(&cur_layers[j].genome)
                    && cur_layers[j].genome.has_vib == orig.genome.has_vib
                    && cur_layers[j].genome.vibdelay == orig.genome.vibdelay
                    && cur_layers[j].genome.vib_cmp == orig.genome.vib_cmp
                    && cur_layers[j].genome.vib_shift == orig.genome.vib_shift
            })
            .collect()
    } else {
        Vec::new()
    };

    Some((k, cand, synth_changed, synced_followers))
}

#[allow(clippy::too_many_arguments)]
pub(super) fn joint_multi_chip_sa_lockstep_cuda<const K: usize>(
    starts: &[([CrossSidLayerSpec; K], u64)],
    n_steps: usize,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> Vec<(f32, [CrossSidLayerSpec; K])> {
    if starts.is_empty() {
        return Vec::new();
    }
    let ms = multispeed.max(0);
    let n_s = samples.len();
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let n_seeds = starts.len();

    struct SeedState<const K: usize> {
        cur_layers: [CrossSidLayerSpec; K],
        layer_wavs: [Vec<Vec<f32>>; K],
        layer_peaks: [Vec<f32>; K],
        layer_raw_peaks: [Vec<f32>; K],
        fixed_for_layer: [FixedLayerSum; K],
        cur_loss: f32,
        best_loss: f32,
        plateau_best_loss: f32,
        sig_best_loss: f32,
        best_layers: [CrossSidLayerSpec; K],
        no_improve_steps: usize,
        no_sig_steps: usize,
        last_reanchor_no_improve: usize,
        reanchor_count: usize,
        top_local: Vec<(f32, [CrossSidLayerSpec; K])>,
        active: bool,
        rng: SmallRng,
    }

    // Batch-render all initial layer waveforms together in ONE GPU call if big enough!
    let mut init_jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
        Vec::with_capacity(n_seeds * K * n_s);
    let mut init_layers_vec: Vec<[CrossSidLayerSpec; K]> = Vec::with_capacity(n_seeds);
    for (s_i, &(mut cur_layers, _)) in starts.iter().enumerate() {
        for layer in cur_layers.iter_mut().skip(1) {
            strip_ringmod_sync_bits(&mut layer.genome);
            layer.vol = layer.vol.clamp(1, 15);
        }
        cur_layers[0].vol = cur_layers[0].vol.clamp(1, 15);
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        for (k, layer) in cur_layers.iter().enumerate() {
            let f_opt = active_filter_opt(&layer.filter);
            for (samp_i, s) in samples.iter().enumerate() {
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
                let job_i = (s_i * K + k) * n_s + samp_i;
                init_jobs_with_idx.push((
                    job_i,
                    build_gpu_note_job_with_filter(&vf, &layer.genome, f_opt, renderer, true, s.midi_pitch),
                ));
            }
        }
        init_layers_vec.push(cur_layers);
    }

    let rendered_init = if !samples.is_empty() {
        try_render_note_jobs_cuda(init_jobs_with_idx, renderer, aa_decim)
    } else {
        None
    };

    let mut states: Vec<SeedState<K>> = Vec::with_capacity(n_seeds);
    for (s_i, &(_, seed_u64)) in starts.iter().enumerate() {
        let cur_layers = init_layers_vec[s_i];
        let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
        let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
        let mut layer_raw_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
        if let Some((ref all_w, ref all_p, ref all_rp)) = rendered_init {
            for k in 0..K {
                let base = (s_i * K + k) * n_s;
                layer_wavs[k] = all_w[base..base + n_s].to_vec();
                layer_peaks[k] = all_p[base..base + n_s].to_vec();
                layer_raw_peaks[k] = all_rp[base..base + n_s].to_vec();
            }
        } else {
            for k in 0..K {
                let (w, p, rp) = render_layer_wavs_with_peak(
                    &cur_layers[k].genome,
                    &cur_layers[k].filter,
                    cur_layers[k].detune_cents,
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
        let cur_loss = eval_joint_layers_with_cache(
            &layer_wavs,
            &layer_peaks,
            &layer_raw_peaks,
            &cur_layers,
            None,
            samples,
            ref_feats,
            &dyns,
            renderer.sr,
            multispeed,
            brightness,
        );
        let fixed_for_layer = build_fixed_sums_for_layers(
            &cur_layers,
            &layer_wavs,
            &layer_peaks,
            &layer_raw_peaks,
            n_s,
        );
        states.push(SeedState {
            cur_layers,
            layer_wavs,
            layer_peaks,
            layer_raw_peaks,
            fixed_for_layer,
            cur_loss,
            best_loss: cur_loss,
            plateau_best_loss: cur_loss,
            sig_best_loss: cur_loss,
            best_layers: cur_layers,
            no_improve_steps: 0,
            no_sig_steps: 0,
            last_reanchor_no_improve: 0,
            reanchor_count: 0,
            top_local: vec![(cur_loss, cur_layers)],
            active: true,
            rng: SmallRng::seed_from_u64(seed_u64),
        });
    }

    if n_steps == 0 || samples.is_empty() {
        return states.into_iter().map(|s| (s.best_loss, s.best_layers)).collect();
    }

    let t_start = 0.040f32;
    let t_end = 0.0015f32;
    let denom = (n_steps.saturating_sub(1)).max(1) as f32;
    let m_props = 24usize;
    let step_adv = 12usize;
    let (plateau_patience, explore_steps, sig_patience) = sa_patience_params(n_steps);
    let funnel_enabled = n_seeds >= 4;
    let (cp_steps, recent_improve_grace) = funnel_checkpoints(n_steps);
    let mut next_cp = 0usize;

    let (min_p, max_p) = sample_pitch_bounds(samples);
    let max_nf = max_rendered_note_frames(samples, ref_feats, ms);
    let mut step = 0usize;
    while step < n_steps {
        let hit_cp = funnel_enabled && next_cp < cp_steps.len() && step >= cp_steps[next_cp];
        if hit_cp {
            let active_losses: Vec<(usize, f32, usize)> = states
                .iter()
                .enumerate()
                .filter(|(_, s)| s.active)
                .map(|(i, s)| (i, s.best_loss, s.no_improve_steps))
                .collect();
            let (donors, laggards) = select_funnel_laggards(&active_losses, recent_improve_grace);
            if next_cp < 2 && !donors.is_empty() && !laggards.is_empty() {
                let donor_snaps: Vec<[CrossSidLayerSpec; K]> =
                    donors.iter().map(|&di| states[di].best_layers).collect();
                for (li_pos, &idx) in laggards.iter().enumerate() {
                    let base_d = donor_snaps[li_pos % donor_snaps.len()];
                    let other_d = donor_snaps[(li_pos + 1) % donor_snaps.len()];
                    let st = &mut states[idx];
                    let mut new_layers = base_d;
                    for k in 0..K {
                        if donor_snaps.len() >= 2 && st.rng.random_bool(0.5) {
                            new_layers[k] = other_d[k];
                        }
                    }
                    if let Some((mk, mc, _, followers)) =
                        propose_joint_layer_mutation(&new_layers, &mut st.rng, ms, min_p, max_p, max_nf)
                    {
                        new_layers[mk] = mc;
                        for &j in &followers {
                            sync_vibrato_from_primary(&mut new_layers[j].genome, &mc.genome);
                        }
                    }
                    for layer in new_layers.iter_mut().skip(1) {
                        strip_ringmod_sync_bits(&mut layer.genome);
                        layer.vol = layer.vol.clamp(1, 15);
                    }
                    let mut nw_arr: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
                    let mut np_arr: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
                    let mut nrp_arr: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
                    for k in 0..K {
                        let (nw, np, nrp) = render_layer_wavs_with_peak(
                            &new_layers[k].genome,
                            &new_layers[k].filter,
                            new_layers[k].detune_cents,
                            samples,
                            ref_feats,
                            renderer,
                            aa_decim,
                        );
                        nw_arr[k] = nw;
                        np_arr[k] = np;
                        nrp_arr[k] = nrp;
                    }
                    let new_l = eval_joint_layers_with_cache(
                        &nw_arr,
                        &np_arr,
                        &nrp_arr,
                        &new_layers,
                        None,
                        samples,
                        ref_feats,
                        &dyns,
                        renderer.sr,
                        multispeed,
                        brightness,
                    );
                    st.cur_layers = new_layers;
                    st.layer_wavs = nw_arr;
                    st.layer_peaks = np_arr;
                    st.layer_raw_peaks = nrp_arr;
                    st.fixed_for_layer = build_fixed_sums_for_layers(
                        &st.cur_layers,
                        &st.layer_wavs,
                        &st.layer_peaks,
                        &st.layer_raw_peaks,
                        n_s,
                    );
                    st.cur_loss = new_l;
                    if new_l.is_finite() {
                        st.plateau_best_loss = new_l;
                        st.sig_best_loss = new_l;
                        if new_l < st.best_loss {
                            st.best_loss = new_l;
                            st.best_layers = new_layers;
                        }
                        record_top_cross_layers(&mut st.top_local, new_l, new_layers, 6);
                    }
                    st.no_improve_steps = 0;
                    st.no_sig_steps = 0;
                    st.last_reanchor_no_improve = 0;
                }
            } else {
                for idx in laggards {
                    states[idx].active = false;
                }
            }
            next_cp += 1;
        }

        let active_cnt = states.iter().filter(|s| s.active).count();
        if active_cnt == 0 {
            break;
        }
        let j_stage = if K == 2 { SUBSTAGE_CROSS_2V } else { SUBSTAGE_CROSS_3V };
        let j_pct = (20 + ((step * 70) / n_steps.max(1))).min(90) as u8;
        let j_best = states.iter().map(|s| s.best_loss).fold(f32::INFINITY, f32::min);
        let frac = (step as f32) / denom;
        let temp = t_start * (t_end / t_start).powf(frac);
        report_subprogress(
            j_stage,
            j_pct,
            active_cnt.min(255) as u8,
            n_seeds.min(255) as u8,
            j_best,
        );
        super::search_1v::report_worker_top_losses(
            step + 1,
            n_steps,
            temp as f64,
            states.iter().filter(|s| s.active).map(|s| s.best_loss),
        );

        // Track best evaluated proposal per seed
        struct PropResult<const K: usize> {
            seed_idx: usize,
            k: usize,
            cand: CrossSidLayerSpec,
            synth_changed: bool,
            followers: Vec<usize>,
            loss: f32,
        }

        let mut per_seed_best: Vec<Option<PropResult<K>>> = (0..n_seeds).map(|_| None).collect();
        let mut gpu_jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            Vec::with_capacity(n_seeds * m_props * n_s);
        // (seed_idx, k, cand, fg_idx, lg_idx, synth_changed)
        let mut gpu_cands: Vec<(usize, usize, CrossSidLayerSpec, usize, usize, bool)> =
            Vec::with_capacity(n_seeds * m_props);
        let mut unchanged_lg: Vec<[Option<usize>; K]> = vec![[None; K]; n_seeds];
        let mut n_gpu_layer_groups = 0usize;

        for (s_i, st) in states.iter_mut().enumerate() {
            if !st.active {
                continue;
            }
            for _ in 0..m_props {
                let Some((k, cand, synth_changed, synced_followers)) =
                    propose_joint_layer_mutation(&st.cur_layers, &mut st.rng, ms, min_p, max_p, max_nf)
                else {
                    continue;
                };
                if !synced_followers.is_empty() {
                    let saved_layers = st.cur_layers;
                    let mut tmp_layers = saved_layers;
                    tmp_layers[0] = cand;
                    let mut f_wavs = st.layer_wavs.clone();
                    let mut f_peaks = st.layer_peaks.clone();
                    let mut f_raw_peaks = st.layer_raw_peaks.clone();
                    let (nw0, np0, nrp0) = render_layer_wavs_with_peak(
                        &cand.genome,
                        &cand.filter,
                        cand.detune_cents,
                        samples,
                        ref_feats,
                        renderer,
                        aa_decim,
                    );
                    f_wavs[0] = nw0;
                    f_peaks[0] = np0;
                    f_raw_peaks[0] = nrp0;
                    for &j in &synced_followers {
                        sync_vibrato_from_primary(&mut tmp_layers[j].genome, &cand.genome);
                        let (nwj, npj, nrpj) = render_layer_wavs_with_peak(
                            &tmp_layers[j].genome,
                            &tmp_layers[j].filter,
                            tmp_layers[j].detune_cents,
                            samples,
                            ref_feats,
                            renderer,
                            aa_decim,
                        );
                        f_wavs[j] = nwj;
                        f_peaks[j] = npj;
                        f_raw_peaks[j] = nrpj;
                    }
                    let l = eval_joint_layers_with_cache(
                        &f_wavs,
                        &f_peaks,
                        &f_raw_peaks,
                        &tmp_layers,
                        None,
                        samples,
                        ref_feats,
                        &dyns,
                        renderer.sr,
                        multispeed,
                        brightness,
                    );
                    if per_seed_best[s_i].as_ref().is_none_or(|b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: true,
                            followers: synced_followers,
                            loss: l,
                        });
                    }
                } else if !synth_changed {
                    let lg_idx = if let Some(cached_lg) = unchanged_lg[s_i][k] {
                        cached_lg
                    } else {
                        let base_spec = &st.cur_layers[k];
                        let f_opt = active_filter_opt(&base_spec.filter);
                        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                        for s in samples {
                            let vf = renderer.build_voice_frames_ex(
                                &base_spec.genome,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                None,
                                exact_sec,
                                base_spec.detune_cents,
                            );
                            gpu_jobs.push(build_gpu_note_job_with_filter(
                                &vf,
                                &base_spec.genome,
                                f_opt,
                                renderer,
                                true,
                                s.midi_pitch,
                            ));
                        }
                        let new_lg = n_gpu_layer_groups;
                        n_gpu_layer_groups += 1;
                        unchanged_lg[s_i][k] = Some(new_lg);
                        new_lg
                    };
                    let fg_idx = s_i * K + k;
                    gpu_cands.push((s_i, k, cand, fg_idx, lg_idx, false));
                } else {
                    let f_opt = active_filter_opt(&cand.filter);
                    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                    for s in samples {
                        let vf = renderer.build_voice_frames_ex(
                            &cand.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            cand.detune_cents,
                        );
                        gpu_jobs.push(build_gpu_note_job_with_filter(&vf, &cand.genome, f_opt, renderer, true, s.midi_pitch));
                    }
                    let lg_idx = n_gpu_layer_groups;
                    n_gpu_layer_groups += 1;
                    let fg_idx = s_i * K + k;
                    gpu_cands.push((s_i, k, cand, fg_idx, lg_idx, true));
                }
            }
        }

        if !gpu_cands.is_empty() {
            let mut fixed_groups: Vec<super::super::eval::FixedLayerAudioGroup<'_>> = Vec::with_capacity(n_seeds * K);
            for st in &states {
                for (fw, fp, frp, fg) in &st.fixed_for_layer {
                    fixed_groups.push((fw.as_slice(), fp.as_slice(), frp.as_slice(), *fg));
                }
            }
            let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = gpu_cands
                .iter()
                .map(|&(s_i, k, ref cand, fg_idx, lg_idx, _)| {
                    let primary_g1 = if k == 0 {
                        &cand.genome
                    } else {
                        &states[s_i].cur_layers[0].genome
                    };
                    (lg_idx, fg_idx, cand.vol, primary_g1)
                })
                .collect();

            let _ts = CrossSidTraceScope::enter("joint_sa");
            let gpu_losses = try_eval_cross_sid_mix_batches_cuda(
                &gpu_jobs,
                &fixed_groups,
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
            );
            if let Some(losses) = gpu_losses {
                for ((s_i, k, cand, _, _, sc), l) in gpu_cands.into_iter().zip(losses) {
                    if per_seed_best[s_i].as_ref().is_none_or(|b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: sc,
                            followers: Vec::new(),
                            loss: l,
                        });
                    }
                }
            } else {
                for (s_i, k, cand, fg_idx, _, sc) in gpu_cands {
                    let l = if !sc {
                        let mut tmp_layers = states[s_i].cur_layers;
                        tmp_layers[k].vol = cand.vol;
                        eval_joint_layers_with_cache(
                            &states[s_i].layer_wavs,
                            &states[s_i].layer_peaks,
                            &states[s_i].layer_raw_peaks,
                            &tmp_layers,
                            None,
                            samples,
                            ref_feats,
                            &dyns,
                            renderer.sr,
                            multispeed,
                            brightness,
                        )
                    } else {
                        let (fw, fp, frp, fg) = fixed_groups[fg_idx];
                        let primary_opt = if k == 0 { None } else { Some(&states[s_i].cur_layers[0].genome) };
                        eval_layer_against_fixed(
                            &cand.genome,
                            &cand.filter,
                            cand.detune_cents,
                            cand.vol,
                            fw,
                            fp,
                            frp,
                            fg,
                            primary_opt,
                            samples,
                            ref_feats,
                            multispeed,
                            brightness,
                            renderer,
                            aa_decim,
                            false,
                        )
                    };
                    if per_seed_best[s_i].as_ref().is_none_or(|b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: sc,
                            followers: Vec::new(),
                            loss: l,
                        });
                    }
                }
            }
        }

        // Apply Metropolis accept & batch-render winning synth updates to keep layer_wavs current
        let mut accepted_renders: Vec<(usize, usize)> = Vec::new();
        for prop_opt in per_seed_best {
            let Some(prop) = prop_opt else { continue };
            let st = &mut states[prop.seed_idx];
            if !st.active {
                continue;
            }
            let accept = prop.loss <= st.cur_loss
                || (temp > 1e-6 && st.rng.random::<f32>() < ((st.cur_loss - prop.loss) / temp).exp());
            if accept {
                st.cur_loss = prop.loss;
                st.cur_layers[prop.k] = prop.cand;
                for &j in &prop.followers {
                    sync_vibrato_from_primary(&mut st.cur_layers[j].genome, &prop.cand.genome);
                    accepted_renders.push((prop.seed_idx, j));
                }
                if prop.synth_changed {
                    accepted_renders.push((prop.seed_idx, prop.k));
                } else {
                    st.fixed_for_layer = build_fixed_sums_for_layers(
                        &st.cur_layers,
                        &st.layer_wavs,
                        &st.layer_peaks,
                        &st.layer_raw_peaks,
                        n_s,
                    );
                }
                if prop.loss.is_finite() {
                    record_top_cross_layers(&mut st.top_local, prop.loss, st.cur_layers, 6);
                }
                if prop.loss < st.best_loss {
                    st.best_loss = prop.loss;
                    st.best_layers = st.cur_layers;
                }
            }
            if prop.loss.is_finite() && prop.loss < st.plateau_best_loss - 1e-4 {
                st.plateau_best_loss = prop.loss;
                st.no_improve_steps = 0;
            } else {
                st.no_improve_steps += step_adv;
            }
            if prop.loss.is_finite() && prop.loss < st.sig_best_loss - 0.002 {
                st.sig_best_loss = prop.loss;
                st.no_sig_steps = 0;
            } else {
                st.no_sig_steps += step_adv;
            }

            let reanchor_interval = (plateau_patience / 2).max(step_adv);
            if st.no_improve_steps >= plateau_patience
                || (step >= explore_steps && st.no_sig_steps >= sig_patience)
            {
                st.active = false;
            } else if st.no_improve_steps == 0 {
                st.last_reanchor_no_improve = 0;
            } else if st.no_improve_steps >= st.last_reanchor_no_improve + reanchor_interval {
                st.last_reanchor_no_improve = st.no_improve_steps;
                if let Some((ra_loss, ra_layers)) = select_reanchor_candidate(
                    &st.cur_layers,
                    st.best_loss,
                    &st.best_layers,
                    &st.top_local,
                    st.reanchor_count,
                    cross_layers_cache_key,
                ) {
                    st.cur_layers = ra_layers;
                    st.cur_loss = ra_loss;
                    for lk in 0..K {
                        accepted_renders.push((prop.seed_idx, lk));
                    }
                }
                st.reanchor_count += 1;
            }
        }

        if !accepted_renders.is_empty() {
            let mut upd_seeds = vec![false; n_seeds];
            for &(s_i, _) in &accepted_renders {
                upd_seeds[s_i] = true;
            }
            let total_acc_jobs = accepted_renders.len() * n_s;
            let acc_cuda = if crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda.has_gpu_feature_extraction() || cuda.has_cross_sid_mix_gpu())
            {
                let mut jobs_with_idx = Vec::with_capacity(total_acc_jobs);
                let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                for (r_idx, &(s_i, lk)) in accepted_renders.iter().enumerate() {
                    let spec = &states[s_i].cur_layers[lk];
                    let f_opt = active_filter_opt(&spec.filter);
                    for (samp_i, s) in samples.iter().enumerate() {
                        let vf = renderer.build_voice_frames_ex(
                            &spec.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            spec.detune_cents,
                        );
                        jobs_with_idx.push((
                            r_idx * n_s + samp_i,
                            build_gpu_note_job_with_filter(&vf, &spec.genome, f_opt, renderer, true, s.midi_pitch),
                        ));
                    }
                }
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim)
            } else {
                None
            };

            if let Some((all_w, all_p, all_rp)) = acc_cuda {
                for (r_idx, &(s_i, lk)) in accepted_renders.iter().enumerate() {
                    let base = r_idx * n_s;
                    states[s_i].layer_wavs[lk] = all_w[base..base + n_s].to_vec();
                    states[s_i].layer_peaks[lk] = all_p[base..base + n_s].to_vec();
                    states[s_i].layer_raw_peaks[lk] = all_rp[base..base + n_s].to_vec();
                }
            } else {
                for &(s_i, lk) in &accepted_renders {
                    let spec = &states[s_i].cur_layers[lk];
                    let (nw, np, nrp) = render_layer_wavs_with_peak(
                        &spec.genome,
                        &spec.filter,
                        spec.detune_cents,
                        samples,
                        ref_feats,
                        renderer,
                        aa_decim,
                    );
                    states[s_i].layer_wavs[lk] = nw;
                    states[s_i].layer_peaks[lk] = np;
                    states[s_i].layer_raw_peaks[lk] = nrp;
                }
            }
            for s_i in 0..n_seeds {
                if upd_seeds[s_i] {
                    let st = &mut states[s_i];
                    st.fixed_for_layer = build_fixed_sums_for_layers(
                        &st.cur_layers,
                        &st.layer_wavs,
                        &st.layer_peaks,
                        &st.layer_raw_peaks,
                        n_s,
                    );
                }
            }
        }

        step += step_adv;
    }

    let j_stage = if K == 2 { SUBSTAGE_CROSS_2V } else { SUBSTAGE_CROSS_3V };
    let j_best = states.iter().map(|s| s.best_loss).fold(f32::INFINITY, f32::min);
    report_subprogress(j_stage, 90, n_seeds.min(255) as u8, n_seeds.min(255) as u8, j_best);
    clear_worker_detail();

    states.into_iter().map(|s| (s.best_loss, s.best_layers)).collect()
}

#[allow(clippy::too_many_arguments)]
pub(super) fn joint_multi_chip_sa<const K: usize>(
    init_layers: [CrossSidLayerSpec; K],
    seed: u64,
    n_steps: usize,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (f32, [CrossSidLayerSpec; K]) {
    let ms = multispeed.max(0);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let mut cur_layers = init_layers;
    for layer in cur_layers.iter_mut().skip(1) {
        strip_ringmod_sync_bits(&mut layer.genome);
        layer.vol = layer.vol.clamp(1, 15);
    }
    cur_layers[0].vol = cur_layers[0].vol.clamp(1, 15);

    let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_raw_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    for k in 0..K {
        let (w, p, rp) = render_layer_wavs_with_peak(
            &cur_layers[k].genome,
            &cur_layers[k].filter,
            cur_layers[k].detune_cents,
            samples,
            ref_feats,
            renderer,
            aa_decim,
        );
        layer_wavs[k] = w;
        layer_peaks[k] = p;
        layer_raw_peaks[k] = rp;
    }

    let mut cur_loss = eval_joint_layers_with_cache(
        &layer_wavs,
        &layer_peaks,
        &layer_raw_peaks,
        &cur_layers,
        None,
        samples,
        ref_feats,
        &dyns,
        renderer.sr,
        multispeed,
        brightness,
    );
    let mut best_loss = cur_loss;
    let mut best_layers = cur_layers;

    if n_steps == 0 || samples.is_empty() {
        return (best_loss, best_layers);
    }

    let mut rng = SmallRng::seed_from_u64(seed);
    let t_start = 0.040f32;
    let t_end = 0.0015f32;
    let denom = (n_steps.saturating_sub(1)).max(1) as f32;
    let (plateau_patience, explore_steps, sig_patience) = sa_patience_params(n_steps);
    let mut plateau_best_loss = best_loss;
    let mut sig_best_loss = best_loss;
    let mut no_improve = 0usize;
    let mut no_sig_improve = 0usize;
    let mut last_reanchor_no_improve = 0usize;
    let mut reanchor_count = 0usize;
    let mut top_local: Vec<(f32, [CrossSidLayerSpec; K])> = vec![(best_loss, cur_layers)];

    let (min_p, max_p) = sample_pitch_bounds(samples);
    let max_nf = max_rendered_note_frames(samples, ref_feats, ms);
    for step in 0..n_steps {
        if no_improve >= plateau_patience || (step >= explore_steps && no_sig_improve >= sig_patience) {
            break;
        }
        let reanchor_interval = (plateau_patience / 2).max(6);
        if no_improve > 0 && no_improve >= last_reanchor_no_improve + reanchor_interval {
            last_reanchor_no_improve = no_improve;
            if let Some((ra_loss, ra_layers)) = select_reanchor_candidate(
                &cur_layers,
                best_loss,
                &best_layers,
                &top_local,
                reanchor_count,
                cross_layers_cache_key,
            ) {
                cur_layers = ra_layers;
                cur_loss = ra_loss;
                for lk in 0..K {
                    let (nw, np, nrp) = render_layer_wavs_with_peak(
                        &cur_layers[lk].genome,
                        &cur_layers[lk].filter,
                        cur_layers[lk].detune_cents,
                        samples,
                        ref_feats,
                        renderer,
                        aa_decim,
                    );
                    layer_wavs[lk] = nw;
                    layer_peaks[lk] = np;
                    layer_raw_peaks[lk] = nrp;
                }
            }
            reanchor_count += 1;
        }
        let frac = (step as f32) / denom;
        let temp = t_start * (t_end / t_start).powf(frac);

        let Some((k, cand, synth_changed, synced_followers)) =
            propose_joint_layer_mutation(&cur_layers, &mut rng, ms, min_p, max_p, max_nf)
        else {
            continue;
        };
        let orig = cur_layers[k];

        if !synced_followers.is_empty() {
            type IndexedLayerRender = (usize, Vec<Vec<f32>>, Vec<f32>, Vec<f32>);
            let saved_layers = cur_layers;
            let mut follower_renders: Vec<IndexedLayerRender> =
                Vec::with_capacity(synced_followers.len() + 1);
            let (nw0, np0, nrp0) = render_layer_wavs_with_peak(
                &cand.genome,
                &cand.filter,
                cand.detune_cents,
                samples,
                ref_feats,
                renderer,
                aa_decim,
            );
            cur_layers[0] = cand;
            follower_renders.push((0, nw0, np0, nrp0));
            for &j in &synced_followers {
                sync_vibrato_from_primary(&mut cur_layers[j].genome, &cand.genome);
                let (nwj, npj, nrpj) = render_layer_wavs_with_peak(
                    &cur_layers[j].genome,
                    &cur_layers[j].filter,
                    cur_layers[j].detune_cents,
                    samples,
                    ref_feats,
                    renderer,
                    aa_decim,
                );
                follower_renders.push((j, nwj, npj, nrpj));
            }
            let saved_wavs: Vec<IndexedLayerRender> = follower_renders
                .iter()
                .map(|&(j, _, _, _)| (j, layer_wavs[j].clone(), layer_peaks[j].clone(), layer_raw_peaks[j].clone()))
                .collect();
            for (j, nw, np, nrp) in follower_renders {
                layer_wavs[j] = nw;
                layer_peaks[j] = np;
                layer_raw_peaks[j] = nrp;
            }
            let cand_loss = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                &cur_layers,
                None,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            );
            let accept = cand_loss <= cur_loss
                || (temp > 1e-6 && rng.random::<f32>() < ((cur_loss - cand_loss) / temp).exp());
            if accept {
                cur_loss = cand_loss;
                if cand_loss.is_finite() {
                    record_top_cross_layers(&mut top_local, cand_loss, cur_layers, 6);
                }
                if cand_loss < best_loss {
                    best_loss = cand_loss;
                    best_layers = cur_layers;
                }
            } else {
                cur_layers = saved_layers;
                for (j, ow, op, orp) in saved_wavs {
                    layer_wavs[j] = ow;
                    layer_peaks[j] = op;
                    layer_raw_peaks[j] = orp;
                }
            }
            if cand_loss.is_finite() && cand_loss < plateau_best_loss - 1e-4 {
                plateau_best_loss = cand_loss;
                no_improve = 0;
                last_reanchor_no_improve = 0;
            } else {
                no_improve += 1;
            }
            if cand_loss.is_finite() && cand_loss < sig_best_loss - 0.002 {
                sig_best_loss = cand_loss;
                no_sig_improve = 0;
            } else {
                no_sig_improve += 1;
            }
            continue;
        }

        let (cand_loss, new_wp) = if synth_changed {
            let (nw, np, nrp) = render_layer_wavs_with_peak(
                &cand.genome,
                &cand.filter,
                cand.detune_cents,
                samples,
                ref_feats,
                renderer,
                aa_decim,
            );
            cur_layers[k] = cand;
            let l = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                &cur_layers,
                Some((k, &nw, &np, &nrp)),
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            );
            (l, Some((nw, np, nrp)))
        } else {
            cur_layers[k].vol = cand.vol;
            let l = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                &cur_layers,
                None,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            );
            (l, None)
        };

        let accept = cand_loss <= cur_loss
            || (temp > 1e-6 && rng.random::<f32>() < ((cur_loss - cand_loss) / temp).exp());
        if accept {
            cur_loss = cand_loss;
            if let Some((nw, np, nrp)) = new_wp {
                layer_wavs[k] = nw;
                layer_peaks[k] = np;
                layer_raw_peaks[k] = nrp;
            }
            if cand_loss.is_finite() {
                record_top_cross_layers(&mut top_local, cand_loss, cur_layers, 6);
            }
            if cand_loss < best_loss {
                best_loss = cand_loss;
                best_layers = cur_layers;
            }
        } else {
            cur_layers[k] = orig;
        }
        if cand_loss.is_finite() && cand_loss < plateau_best_loss - 1e-4 {
            plateau_best_loss = cand_loss;
            no_improve = 0;
            last_reanchor_no_improve = 0;
        } else {
            no_improve += 1;
        }
        if cand_loss.is_finite() && cand_loss < sig_best_loss - 0.002 {
            sig_best_loss = cand_loss;
            no_sig_improve = 0;
        } else {
            no_sig_improve += 1;
        }
    }

    (best_loss, best_layers)
}
