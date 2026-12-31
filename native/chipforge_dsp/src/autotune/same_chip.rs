use super::cross_sid::CrossSidLayerSpec;
use super::eval::{
    build_gpu_note_job_with_filter, fused_batch_cfg, strip_ringmod_sync_bits, try_upload_ref_handle,
};
use super::seeds::{clamp_cmd_setsr_invariant, set_wt_rows_with_loop};
use super::*;

/// Optimizes real independent Single-SID `SameChip2v` & `SameChip3v` melodic tiers (#16)
/// with per-Voice `$D417` filter routing: on one SID chip, at most ONE shared filter is active
/// and each independent voice (`g_k, detune_k, vol_k`) routes either through that shared filter
/// or DRY (`FilterSpec::default()`).
#[allow(clippy::too_many_arguments)]
pub fn optimize_melodic_same_chip_ex(
    cross: &CrossSidVariantsResult,
    base_1v_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    rm_2v_seed: Option<(&SidGenome, &FilterSpec, f32)>,
) -> CrossSidVariantsResult {
    let mut out = CrossSidVariantsResult::default();
    if samples.is_empty() || samples.len() != ref_feats.len() {
        return out;
    }
    let ms = multispeed.max(1);
    let aa_decim = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let dry_f = FilterSpec::default();

    let ms_val = ms_u8(multispeed);
    let cuda_shared_engine = crate::cuda_backend::global_cuda_engine()
        .filter(|cuda| cuda.has_shared_filter_gpu() && cuda.has_gpu_loss_eval());
    let cuda_ref_handle = if cuda_shared_engine.is_some() {
        try_upload_ref_handle(ref_feats)
    } else {
        None
    };

    let render_vram_voice = |g: &SidGenome, detune_cents: f32, target_nf: Option<usize>| -> Option<(crate::cuda_backend::VramDryBuffer, usize)> {
        let cuda = cuda_shared_engine?;
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let mut jobs = Vec::with_capacity(samples.len());
        let (mut min_nf, mut max_nf) = (usize::MAX, 0usize);
        for s in samples {
            let vf = renderer.build_voice_frames_ex(
                g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                1,
                false,
                None,
                exact_sec,
                detune_cents,
            );
            let nf = vf.n_frames.max(1);
            min_nf = min_nf.min(nf);
            max_nf = max_nf.max(nf);
            jobs.push(build_gpu_note_job_with_filter(&vf, g, None, renderer, false, s.midi_pitch));
        }
        let nf = target_nf.map_or(max_nf, |tnf| tnf.max(max_nf));
        if nf == 0 || nf > 256 || nf.saturating_sub(min_nf) > 2 {
            return None;
        }
        let n_out = nf * renderer.samples_per_frame;
        let buf = cuda
            .render_dry_batch_to_vram(
                &jobs,
                crate::cuda_backend::FusedBatchConfig {
                    peak_norm: false,
                    ..fused_batch_cfg(renderer, nf, n_out, aa_decim)
                },
            )
            .ok()?;
        Some((buf, nf))
    };

    let eval_k_vram_shared = |vram_drys: &[crate::cuda_backend::VramDryBuffer],
                              nf_common: usize,
                              layers: &[CrossSidLayerSpec],
                              filt_mask: &[bool],
                              shared_f: &FilterSpec|
     -> Option<f32> {
        let cuda = cuda_shared_engine?;
        let ref_h = cuda_ref_handle.as_ref()?;
        let k_len = layers.len().min(3);
        if vram_drys.len() < k_len || (k_len != 2 && k_len != 3) {
            return None;
        }
        trace_gpu_dispatch(&GPU_SHARED_DISPATCH_COUNT, "shared_filter_eval", k_len, nf_common, nf_common);
        let mut vmask = 0u8;
        for (i, &is_f) in filt_mask.iter().enumerate().take(k_len) {
            if is_f {
                vmask |= 1u8 << i;
            }
        }
        let has_filter = shared_f.filt_enabled != 0 && vmask != 0;
        let sf_opt = if has_filter { Some(shared_f) } else { None };
        let (f_cut, f_res, f_fmode) = if let Some(sf) = sf_opt {
            renderer.compute_filter_frames_raw(Some(sf), nf_common, 60)
        } else {
            (vec![0xFF; nf_common], vec![0; nf_common], vec![0x90; nf_common])
        };
        let has_kt = sf_opt.is_some_and(|sf| crate::sid_model::filter_keytrack_factor(sf.filt_res) != 0.0);
        let n_out = nf_common * renderer.samples_per_frame;
        let mut s_jobs = Vec::with_capacity(samples.len());
        for (si, s) in samples.iter().enumerate() {
            let mut peak = vram_drys[0].env_peaks[si].max(vram_drys[1].env_peaks[si]);
            if k_len == 3 {
                peak = peak.max(vram_drys[2].env_peaks[si]);
            }
            let (frame_cut, frame_res, frame_fmode) = if has_kt && s.midi_pitch != 60 {
                renderer.compute_filter_frames_raw(sf_opt, nf_common, s.midi_pitch)
            } else {
                (f_cut.clone(), f_res.clone(), f_fmode.clone())
            };
            s_jobs.push(crate::cuda_backend::SharedFilterJob {
                idx1: si,
                idx2: si,
                idx3: if k_len == 3 { Some(si) } else { None },
                gain1: 1.0,
                gain2: 1.0,
                gain3: if k_len == 3 { 1.0 } else { 0.0 },
                frame_cut,
                frame_res,
                frame_fmode,
                voice_filt_mask: vmask,
                has_filter,
                trim_test_f0: false,
                midi_pitch: s.midi_pitch,
                gate_sec: Some(s.gate_sec as f64),
                env_peak: peak,
            });
        }
        let dry_v3 = if k_len == 3 { Some(&vram_drys[2]) } else { None };
        let losses = cuda
            .apply_shared_filter_losses_batch(
                &crate::cuda_backend::SharedFilterInputs {
                    dry_v1: &vram_drys[0],
                    dry_v2: &vram_drys[1],
                    dry_v3,
                    shared_jobs: &s_jobs,
                },
                &crate::cuda_backend::MelodicLossInputs {
                    ref_handle: ref_h,
                    genomes: &[layers[0].genome],
                    sample_dyns: &dyns,
                    patch_flags: None,
                    loss_cfg: crate::cuda_backend::LossEvalConfig {
                        brightness,
                        multispeed: ms_val,
                        include_fine_am: true,
                        fast_f1_loss: false,
                    },
                },
                fused_batch_cfg(renderer, nf_common, n_out, aa_decim),
            )
            .ok()?;
        let base_l = losses.first().copied()?;
        let extra_gs: Vec<&SidGenome> = layers[1..k_len].iter().map(|l| &l.genome).collect();
        Some(base_l + crate::loss::compute_extra_layers_pitch_penalty(ref_feats, &extra_gs))
    };

    // Pre-filter dry buffer per voice (per sample): `(dry_buf, n_frames, env_peak)`
    let exact_sec_dry = uniform_exact_total_sec(samples, ref_feats);
    let render_dry_voice_ex = |g: &SidGenome, detune_cents: f32, voices_mode: i32| -> Vec<(Vec<f32>, usize, f32)> {
        samples
            .iter()
            .map(|s| {
                let (dry, nf, _t0, ep) = renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                    g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    voices_mode,
                    false,
                    detune_cents,
                    aa_decim,
                    None,
                    exact_sec_dry,
                );
                (dry, nf, ep)
            })
            .collect()
    };
    let render_dry_voice = |g: &SidGenome, detune_cents: f32| -> Vec<(Vec<f32>, usize, f32)> {
        render_dry_voice_ex(g, detune_cents, 1)
    };

    // True MOS 8580 / 6581 single-SID shared-filter mix (B2): filtered voices summed BEFORE
    // the single nonlinear `FilterFp`, DRY voices bypass directly into the SID mixer, reusing
    // cached pre-filter dry buffers per voice (A1).
    let eval_k_dry_shared = |dry_cache: &[Vec<(Vec<f32>, usize, f32)>],
                             layers: &[CrossSidLayerSpec],
                             filt_mask: &[bool],
                             shared_f: &FilterSpec|
     -> f32 {
        let k_len = layers.len().min(3);
        let mut vmask = 0u8;
        for (i, &is_f) in filt_mask.iter().enumerate().take(k_len) {
            if is_f {
                vmask |= 1u8 << i;
            }
        }
        let sf_opt = if shared_f.filt_enabled != 0 && vmask != 0 {
            Some(shared_f)
        } else {
            None
        };
        let mut cand_feats = Vec::with_capacity(samples.len());
        for (si, s) in samples.iter().enumerate() {
            let mut voice_refs: Vec<(&[f32], f32)> = Vec::with_capacity(k_len);
            let mut max_nf = 1usize;
            let mut peak = 0.0f32;
            for voice_samples in dry_cache.iter().take(k_len) {
                let (ref buf, nf, ep) = voice_samples[si];
                if nf > max_nf {
                    max_nf = nf;
                }
                if ep > peak {
                    peak = ep;
                }
                voice_refs.push((buf.as_slice(), 1.0f32));
            }
            let mixed = renderer.apply_shared_single_sid_filter_ex(
                &voice_refs,
                max_nf,
                sf_opt,
                vmask,
                aa_decim,
                s.midi_pitch,
            );
            if mixed.is_empty() {
                return f32::INFINITY;
            }
            cand_feats.push(compute_audio_features(
                &mixed,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                peak,
            ));
        }
        let extra_gs: Vec<&SidGenome> = layers[1..k_len].iter().map(|l| &l.genome).collect();
        compute_patch_loss_ms(
            ref_feats,
            &cand_feats,
            &layers[0].genome,
            &dyns,
            brightness,
            ms_u8(multispeed),
        ) + crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats)
          + crate::loss::compute_extra_layers_pitch_penalty(ref_feats, &extra_gs)
    };

    type VoiceDrySampleCache = Vec<Vec<(Vec<f32>, usize, f32)>>;
    // Generic Single-SID Joint-SA preserving the $D417 shared-filter invariant (at most 1 shared filter)
    // and caching pre-filter dry buffers per voice (in VRAM on CUDA, or host fallback).
    let run_same_chip_sa = |mut layers: Vec<CrossSidLayerSpec>,
                            filt_mask: Vec<bool>,
                            shared_f: FilterSpec,
                            mut best_l: f32,
                            mut cur_vram_opt: Option<(Vec<crate::cuda_backend::VramDryBuffer>, usize)>,
                            mut cur_dry_opt: Option<VoiceDrySampleCache>,
                            n_steps: usize,
                            seed: u64,
                            layer0_locked: bool|
     -> (f32, Vec<CrossSidLayerSpec>) {
        let mut rng = SmallRng::seed_from_u64(seed);
        let mut cur_l = best_l;
        let mut cur_layers = layers.clone();
        let mut cur_mask = filt_mask;
        let mut cur_sf = shared_f;
        if cur_vram_opt.is_none() && cur_dry_opt.is_none() {
            cur_dry_opt = Some(
                cur_layers
                    .iter()
                    .map(|l| render_dry_voice(&l.genome, l.detune_cents))
                    .collect(),
            );
        }
        let k_len = layers.len();
        let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];

        for step in 0..n_steps {
            let base_pct = if k_len == 2 { 10 } else { 55 };
            let span_pct = if k_len == 2 { 35 } else { 40 };
            let pct = (base_pct + (step * span_pct) / n_steps.max(1)).min(95) as u8;
            report_subprogress(SUBSTAGE_SAME_CHIP, pct, 1, 1, best_l);
            let mut nxt_layers = cur_layers.clone();
            let mut nxt_mask = cur_mask.clone();
            let mut nxt_sf = cur_sf;
            let mut pick = rng.random_range(0..k_len);
            let act = rng.random_range(0..100);
            if layer0_locked && pick == 0 && !(20..40).contains(&act) {
                pick = 1.min(k_len - 1);
            }
            if act < 20 {
                // Mutate ADSR of voice `pick`
                let g = &mut nxt_layers[pick].genome;
                let a = ((g.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let d = ((g.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s = (((g.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let r = ((g.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                g.ad = (a << 4) | d;
                g.sr = (s << 4) | r;
                enforce_nohr_noise_invariant(g, ms);
                clamp_cmd_setsr_invariant(g);
            } else if act < 40 {
                // Mutate shared SID filter (applied identically to all filtered voices!) or toggle $D417 voice bit
                if rng.random_bool(0.25) {
                    nxt_mask[pick] = !nxt_mask[pick];
                } else if nxt_sf.filt_enabled == 0 {
                    nxt_sf = FilterSpec {
                        filt_enabled: 1,
                        filt_mode: modes[rng.random_range(0..modes.len())],
                        filt_cutoff: rng.random_range(0x18..=0xC8),
                        filt_res: rng.random_range(1..=12),
                        filt_voice_mask: 0x07,
                        ..FilterSpec::default()
                    };
                    nxt_mask[pick] = true;
                } else {
                    match rng.random_range(0..4) {
                        0 => nxt_sf.filt_mode = modes[rng.random_range(0..modes.len())],
                        1 => {
                            let kt = nxt_sf.filt_res & 0xF0;
                            let new_res = (((nxt_sf.filt_res & 0x0F) as i32) + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                            nxt_sf.filt_res = kt | (new_res & 0x0F);
                        }
                        2 => {
                            if nxt_sf.filt_env_ticks > 0 && rng.random_bool(0.30) {
                                nxt_sf.filt_env_ticks = 0;
                                nxt_sf.filt_env_step = 0;
                            } else {
                                nxt_sf.filt_stage2_delay = 0;
                                nxt_sf.filt_env_start = rng.random_range(0x20..=0xD8);
                                nxt_sf.filt_env_ticks = rng.random_range(6..=20);
                                let st = rng.random_range(-12i8..=10i8);
                                nxt_sf.filt_env_step = if st == 0 { -6 } else { st };
                            }
                        }
                        _ => nxt_sf.filt_cutoff = ((nxt_sf.filt_cutoff as i32) + rng.random_range(-18..=18)).clamp(0x04, 0xFF) as u8,
                    }
                    crate::shared_opt::sanitize_filter_spec_for_chip(&mut nxt_sf, renderer.is_6581);
                }
            } else if act < 60 && pick > 0 {
                // Mutate secondary voice waveform / harmonic interval (0, +12, +19, +24, +28)
                let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81];
                let w = waves[rng.random_range(0..waves.len())];
                let n_off = if w == 0x81 {
                    [0x00u8, 0x80 | 48, 0x80 | 58, 0x80 | 68][rng.random_range(0..4)]
                } else {
                    [0x00u8, 0x0C, 0x13, 0x18, 0x1C][rng.random_range(0..5)]
                };
                set_wt_rows_with_loop(&mut nxt_layers[pick].genome, &[(w, n_off)], -1);
                strip_ringmod_sync_bits(&mut nxt_layers[pick].genome);
                sanitize_pulsetable(&mut nxt_layers[pick].genome);
                enforce_nohr_noise_invariant(&mut nxt_layers[pick].genome, ms);
            } else if act < 75 && genome_uses_pulse(&nxt_layers[pick].genome) {
                let g = &mut nxt_layers[pick].genome;
                g.pt_init = ((g.pt_init as i32) + rng.random_range(-160..=160)).clamp(0x0080, 0x08C0) as u16;
                sanitize_pulsetable(g);
            } else if act < 88 && pick > 0 {
                let base_semi = (nxt_layers[pick].detune_cents / 100.0).round() * 100.0;
                let micro = nxt_layers[pick].detune_cents - base_semi;
                nxt_layers[pick].detune_cents = base_semi + (micro + rng.random_range(-4.0f32..=4.0)).clamp(-12.0, 12.0);
            } else {
                // Single-SID voices share $D418; balance level via ADSR sustain/decay instead
                let g = &mut nxt_layers[pick].genome;
                let d = ((g.ad & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                let s = (((g.sr >> 4) & 0x0F) as i32 + rng.random_range(-4..=4)).clamp(0, 15) as u8;
                g.ad = (g.ad & 0xF0) | d;
                g.sr = (s << 4) | (g.sr & 0x0F);
                enforce_nohr_noise_invariant(g, ms);
                clamp_cmd_setsr_invariant(g);
            }

            // Enforce $D417 single-SID shared filter & shared $D418 volume invariant on every voice
            for i in 0..k_len {
                nxt_layers[i].filter = if nxt_mask[i] && nxt_sf.filt_enabled != 0 { nxt_sf } else { dry_f };
                nxt_layers[i].vol = 15;
                if i > 0 || k_len >= 3 || !layer0_locked {
                    strip_ringmod_sync_bits(&mut nxt_layers[i].genome);
                }
                if i == 0 {
                    nxt_layers[i].detune_cents = 0.0;
                }
            }

            let dry_changed = nxt_layers[pick].genome != cur_layers[pick].genome
                || (nxt_layers[pick].detune_cents - cur_layers[pick].detune_cents).abs() > 1e-4;
            let filt_changed = nxt_sf != cur_sf || nxt_mask != cur_mask || nxt_layers[pick].vol != cur_layers[pick].vol;
            if !dry_changed && !filt_changed {
                continue;
            }

            let (lv, saved_vram, saved_dry) = if let Some((ref mut cur_vram, nf_c)) = cur_vram_opt {
                let mut swapped: Option<(usize, crate::cuda_backend::VramDryBuffer)> = None;
                let mut ok = true;
                if dry_changed {
                    if let Some((new_vb, new_nf)) = render_vram_voice(
                        &nxt_layers[pick].genome,
                        nxt_layers[pick].detune_cents,
                        Some(nf_c),
                    ) {
                        if new_nf == nf_c {
                            let old_vb = std::mem::replace(&mut cur_vram[pick], new_vb);
                            swapped = Some((pick, old_vb));
                        } else {
                            ok = false;
                        }
                    } else {
                        ok = false;
                    }
                }
                if ok {
                    if let Some(gpu_lv) =
                        eval_k_vram_shared(cur_vram, nf_c, &nxt_layers, &nxt_mask, &nxt_sf)
                    {
                        (gpu_lv, swapped, None)
                    } else {
                        if let Some((idx, old_vb)) = swapped {
                            cur_vram[idx] = old_vb;
                        }
                        continue;
                    }
                } else {
                    continue;
                }
            } else {
                let cur_dry = cur_dry_opt.as_mut().unwrap();
                let saved_dry = if dry_changed {
                    let new_d = render_dry_voice(&nxt_layers[pick].genome, nxt_layers[pick].detune_cents);
                    Some(std::mem::replace(&mut cur_dry[pick], new_d))
                } else {
                    None
                };
                let host_lv = eval_k_dry_shared(cur_dry, &nxt_layers, &nxt_mask, &nxt_sf);
                (host_lv, None, saved_dry)
            };
            let temp = (0.06 * (1.0 - (step as f32) / (n_steps as f32))).max(0.008);
            let delta = lv - cur_l;
            if delta < -1e-4 || (delta > 0.0 && rng.random::<f32>() < (-delta / temp).exp()) {
                cur_l = lv;
                cur_layers = nxt_layers;
                cur_mask = nxt_mask;
                cur_sf = nxt_sf;
                if lv < best_l {
                    best_l = lv;
                    layers = cur_layers.clone();
                }
            } else if let Some((idx, old_vb)) = saved_vram {
                if let Some((ref mut cur_vram, _)) = cur_vram_opt {
                    cur_vram[idx] = old_vb;
                }
            } else if let Some(old_d) = saved_dry {
                if let Some(ref mut cur_dry) = cur_dry_opt {
                    cur_dry[pick] = old_d;
                }
            }
        }
        (best_l, layers)
    };

    // --- 1. Independent SameChip2v ---
    let mut best_2v_loss = base_1v_loss;
    if cross.has_cross_2v != 0 {
        report_subprogress(SUBSTAGE_SAME_CHIP, 5, 1, 1, base_1v_loss);
        let mut base_l0_g = cross.cross_2v_genomes[0];
        strip_ringmod_sync_bits(&mut base_l0_g);
        let base_l0 = CrossSidLayerSpec {
            genome: base_l0_g,
            filter: cross.cross_2v_filters[0],
            detune_cents: 0.0,
            vol: 15,
        };
        let mut base_l1_g = cross.cross_2v_genomes[1];
        strip_ringmod_sync_bits(&mut base_l1_g);
        let base_l1 = CrossSidLayerSpec {
            genome: base_l1_g,
            filter: cross.cross_2v_filters[1],
            detune_cents: cross.cross_2v_detune_cents[1],
            vol: 15,
        };
        let vram2_opt: Option<(Vec<crate::cuda_backend::VramDryBuffer>, usize)> = if cuda_ref_handle.is_some() {
            match (
                render_vram_voice(&base_l0.genome, 0.0, None),
                render_vram_voice(&base_l1.genome, base_l1.detune_cents, None),
            ) {
                (Some((v0, nf0)), Some((v1, nf1))) if nf0 == nf1 => Some((vec![v0, v1], nf0)),
                (Some((v0, nf0)), Some((v1, nf1))) if nf0.abs_diff(nf1) <= 2 => {
                    let nf = nf0.max(nf1);
                    let a0 = if nf0 < nf {
                        drop(v0);
                        render_vram_voice(&base_l0.genome, 0.0, Some(nf)).map(|(b, _)| b)
                    } else {
                        Some(v0)
                    };
                    let a1 = if nf1 < nf {
                        drop(v1);
                        render_vram_voice(&base_l1.genome, base_l1.detune_cents, Some(nf)).map(|(b, _)| b)
                    } else {
                        Some(v1)
                    };
                    match (a0, a1) {
                        (Some(x0), Some(x1)) => Some((vec![x0, x1], nf)),
                        _ => None,
                    }
                }
                _ => None,
            }
        } else {
            None
        };
        let dry2_opt = if vram2_opt.is_none() {
            Some(vec![
                render_dry_voice(&base_l0.genome, 0.0),
                render_dry_voice(&base_l1.genome, base_l1.detune_cents),
            ])
        } else {
            None
        };
        let mut routings: Vec<(Vec<CrossSidLayerSpec>, Vec<bool>, FilterSpec)> = Vec::new();
        if base_l0.filter.filt_enabled != 0 {
            let mut l1_d = base_l1;
            l1_d.filter = dry_f;
            routings.push((vec![base_l0, l1_d], vec![true, false], base_l0.filter));
            let mut l1_s = base_l1;
            l1_s.filter = base_l0.filter;
            routings.push((vec![base_l0, l1_s], vec![true, true], base_l0.filter));
        }
        if base_l1.filter.filt_enabled != 0 {
            let mut l0_d = base_l0;
            l0_d.filter = dry_f;
            routings.push((vec![l0_d, base_l1], vec![false, true], base_l1.filter));
        }
        if routings.is_empty() {
            let mut l0_d = base_l0; l0_d.filter = dry_f;
            let mut l1_d = base_l1; l1_d.filter = dry_f;
            routings.push((vec![l0_d, l1_d], vec![false, false], dry_f));
        }

        let mut best_init: Option<(f32, Vec<CrossSidLayerSpec>, Vec<bool>, FilterSpec)> = None;
        for (rl, rm, sf) in routings {
            let lv = if let Some((ref vram2, nf_c)) = vram2_opt {
                eval_k_vram_shared(vram2, nf_c, &rl, &rm, &sf).unwrap_or_else(|| {
                    let host2 = vec![
                        render_dry_voice(&base_l0.genome, 0.0),
                        render_dry_voice(&base_l1.genome, base_l1.detune_cents),
                    ];
                    eval_k_dry_shared(&host2, &rl, &rm, &sf)
                })
            } else {
                eval_k_dry_shared(dry2_opt.as_ref().unwrap(), &rl, &rm, &sf)
            };
            if best_init.as_ref().is_none_or(|b| lv < b.0) {
                best_init = Some((lv, rl, rm, sf));
            }
        }
        if let Some((init_l, init_layers, init_mask, init_sf)) = best_init {
            let (fin_l, fin_layers) = run_same_chip_sa(
                init_layers,
                init_mask,
                init_sf,
                init_l,
                vram2_opt,
                dry2_opt,
                36,
                0x5C20_0001 ^ (base_l0.genome.ad as u64),
                false,
            );
            if fin_l.is_finite() && fin_l < base_1v_loss {
                out.has_cross_2v = 1;
                out.cross_2v_loss = fin_l;
                out.cross_2v_genomes = [fin_layers[0].genome, fin_layers[1].genome];
                out.cross_2v_filters = [fin_layers[0].filter, fin_layers[1].filter];
                out.cross_2v_detune_cents = [fin_layers[0].detune_cents, fin_layers[1].detune_cents];
                out.cross_2v_layer_vol = [fin_layers[0].vol, fin_layers[1].vol];
                best_2v_loss = fin_l;
            }
        }
    }

    // --- 2. Independent SameChip3v ---
    if cross.has_cross_3v != 0 {
        report_subprogress(SUBSTAGE_SAME_CHIP, 50, 1, 1, best_2v_loss);
        let mut base3: [CrossSidLayerSpec; 3] = [
            CrossSidLayerSpec { genome: cross.cross_3v_genomes[0], filter: cross.cross_3v_filters[0], detune_cents: 0.0, vol: 15 },
            CrossSidLayerSpec { genome: cross.cross_3v_genomes[1], filter: cross.cross_3v_filters[1], detune_cents: cross.cross_3v_detune_cents[1], vol: 15 },
            CrossSidLayerSpec { genome: cross.cross_3v_genomes[2], filter: cross.cross_3v_filters[2], detune_cents: cross.cross_3v_detune_cents[2], vol: 15 },
        ];
        for l in &mut base3 {
            strip_ringmod_sync_bits(&mut l.genome);
        }
        let vram3_opt: Option<(Vec<crate::cuda_backend::VramDryBuffer>, usize)> = if cuda_ref_handle.is_some() {
            match (
                render_vram_voice(&base3[0].genome, 0.0, None),
                render_vram_voice(&base3[1].genome, base3[1].detune_cents, None),
                render_vram_voice(&base3[2].genome, base3[2].detune_cents, None),
            ) {
                (Some((v0, nf0)), Some((v1, nf1)), Some((v2, nf2))) if nf0 == nf1 && nf0 == nf2 => {
                    Some((vec![v0, v1, v2], nf0))
                }
                (Some((v0, nf0)), Some((v1, nf1)), Some((v2, nf2))) => {
                    let nf_min = nf0.min(nf1).min(nf2);
                    let nf = nf0.max(nf1).max(nf2);
                    if nf.saturating_sub(nf_min) <= 2 {
                        let a0 = if nf0 < nf {
                            drop(v0);
                            render_vram_voice(&base3[0].genome, 0.0, Some(nf)).map(|(b, _)| b)
                        } else {
                            Some(v0)
                        };
                        let a1 = if nf1 < nf {
                            drop(v1);
                            render_vram_voice(&base3[1].genome, base3[1].detune_cents, Some(nf)).map(|(b, _)| b)
                        } else {
                            Some(v1)
                        };
                        let a2 = if nf2 < nf {
                            drop(v2);
                            render_vram_voice(&base3[2].genome, base3[2].detune_cents, Some(nf)).map(|(b, _)| b)
                        } else {
                            Some(v2)
                        };
                        match (a0, a1, a2) {
                            (Some(x0), Some(x1), Some(x2)) => Some((vec![x0, x1, x2], nf)),
                            _ => None,
                        }
                    } else {
                        None
                    }
                }
                _ => None,
            }
        } else {
            None
        };
        let dry3_opt = if vram3_opt.is_none() {
            Some(vec![
                render_dry_voice(&base3[0].genome, 0.0),
                render_dry_voice(&base3[1].genome, base3[1].detune_cents),
                render_dry_voice(&base3[2].genome, base3[2].detune_cents),
            ])
        } else {
            None
        };
        let mut shared_cands: Vec<FilterSpec> = Vec::new();
        for l in &base3 {
            if l.filter.filt_enabled != 0 && !shared_cands.contains(&l.filter) {
                shared_cands.push(l.filter);
            }
        }
        if shared_cands.is_empty() {
            shared_cands.push(dry_f);
        }
        let mut best_init3: Option<(f32, Vec<CrossSidLayerSpec>, Vec<bool>, FilterSpec)> = None;
        for sf in shared_cands {
            let masks: [[bool; 3]; 3] = [
                [base3[0].filter == sf && sf.filt_enabled != 0, base3[1].filter == sf && sf.filt_enabled != 0, base3[2].filter == sf && sf.filt_enabled != 0],
                [sf.filt_enabled != 0, sf.filt_enabled != 0, sf.filt_enabled != 0],
                [sf.filt_enabled != 0, false, false],
            ];
            for m in masks {
                let mut rl = base3.to_vec();
                for i in 0..3 {
                    rl[i].filter = if m[i] { sf } else { dry_f };
                }
                let lv = if let Some((ref vram3, nf_c)) = vram3_opt {
                    eval_k_vram_shared(vram3, nf_c, &rl, &m, &sf).unwrap_or_else(|| {
                        let host3 = vec![
                            render_dry_voice(&base3[0].genome, 0.0),
                            render_dry_voice(&base3[1].genome, base3[1].detune_cents),
                            render_dry_voice(&base3[2].genome, base3[2].detune_cents),
                        ];
                        eval_k_dry_shared(&host3, &rl, &m, &sf)
                    })
                } else {
                    eval_k_dry_shared(dry3_opt.as_ref().unwrap(), &rl, &m, &sf)
                };
                if best_init3.as_ref().is_none_or(|b| lv < b.0) {
                    best_init3 = Some((lv, rl, m.to_vec(), sf));
                }
            }
        }
        if let Some((init_l, init_layers, init_mask, init_sf)) = best_init3 {
            let (fin_l, fin_layers) = run_same_chip_sa(
                init_layers,
                init_mask,
                init_sf,
                init_l,
                vram3_opt,
                dry3_opt,
                36,
                0x5C30_0002 ^ (base3[0].genome.ad as u64),
                false,
            );
            if fin_l.is_finite() && fin_l < best_2v_loss.min(base_1v_loss) {
                out.has_cross_3v = 1;
                out.cross_3v_loss = fin_l;
                out.cross_3v_genomes = [fin_layers[0].genome, fin_layers[1].genome, fin_layers[2].genome];
                out.cross_3v_filters = [fin_layers[0].filter, fin_layers[1].filter, fin_layers[2].filter];
                out.cross_3v_detune_cents = [fin_layers[0].detune_cents, fin_layers[1].detune_cents, fin_layers[2].detune_cents];
                out.cross_3v_layer_vol = [fin_layers[0].vol, fin_layers[1].vol, fin_layers[2].vol];
            }
        }
    }

    // --- 3. RingMod/Sync 2V (Layer 0) + 1 Independent Voice (Layer 1) -> SameChip3v (2 layers, 3 hardware voices) ---
    if let Some((rm_g, rm_f, rm_l)) = rm_2v_seed {
        if super::variants::genome_has_mod_bits(rm_g) {
            report_subprogress(SUBSTAGE_SAME_CHIP, 72, 1, 1, out.cross_3v_loss.min(best_2v_loss));
            let base_l0 = CrossSidLayerSpec {
                genome: *rm_g,
                filter: *rm_f,
                detune_cents: 0.0,
                vol: 15,
            };
            let dry_l0 = render_dry_voice(&base_l0.genome, 0.0);

            let mut l1_cands: Vec<(SidGenome, FilterSpec, f32)> = Vec::with_capacity(8);
            let mut push_l1_cand = |mut g: SidGenome, f: FilterSpec, det: f32| {
                strip_ringmod_sync_bits(&mut g);
                if !l1_cands.iter().any(|(eg, _, ed)| *eg == g && (*ed - det).abs() < 1e-3) {
                    l1_cands.push((g, f, det));
                }
            };
            if cross.has_cross_2v != 0 {
                push_l1_cand(cross.cross_2v_genomes[1], cross.cross_2v_filters[1], cross.cross_2v_detune_cents[1]);
                push_l1_cand(cross.cross_2v_genomes[0], cross.cross_2v_filters[0], cross.cross_2v_detune_cents[0]);
            }
            if cross.has_cross_3v != 0 {
                push_l1_cand(cross.cross_3v_genomes[1], cross.cross_3v_filters[1], cross.cross_3v_detune_cents[1]);
                push_l1_cand(cross.cross_3v_genomes[2], cross.cross_3v_filters[2], cross.cross_3v_detune_cents[2]);
            }
            for &(w, n_off, ad, sr, pw) in &[
                (0x11u8, 0x00u8, 0x08u8, 0xC4u8, 0x0800u16),
                (0x11u8, 0x0Cu8, 0x08u8, 0xC4u8, 0x0800u16),
                (0x41u8, 0x00u8, 0x07u8, 0xA4u8, 0x0800u16),
                (0x81u8, 0x80u8 | 58u8, 0x03u8, 0x03u8, 0x0800u16),
            ] {
                let mut g = SidGenome {
                    ad,
                    sr,
                    gatetimer: base_l0.genome.gatetimer,
                    firstwave: 0xFF,
                    pt_init: pw,
                    ..Default::default()
                };
                set_wt_rows_with_loop(&mut g, &[(w, n_off)], -1);
                sanitize_pulsetable(&mut g);
                enforce_nohr_noise_invariant(&mut g, ms);
                clamp_cmd_setsr_invariant(&mut g);
                push_l1_cand(g, dry_f, 0.0);
            }

            type Rm3InitCandidate = (
                f32,
                Vec<CrossSidLayerSpec>,
                Vec<bool>,
                FilterSpec,
                VoiceDrySampleCache,
            );
            let mut best_rm3_init: Option<Rm3InitCandidate> = None;
            for (c_g, c_f, c_det) in l1_cands {
                let dry_l1 = render_dry_voice(&c_g, c_det);
                let dry_pair = vec![dry_l0.clone(), dry_l1];
                let base_l1 = CrossSidLayerSpec {
                    genome: c_g,
                    filter: c_f,
                    detune_cents: c_det,
                    vol: 15,
                };
                let mut routings: Vec<(Vec<CrossSidLayerSpec>, Vec<bool>, FilterSpec)> = Vec::new();
                if base_l0.filter.filt_enabled != 0 {
                    let mut l1_d = base_l1;
                    l1_d.filter = dry_f;
                    routings.push((vec![base_l0, l1_d], vec![true, false], base_l0.filter));
                    let mut l1_s = base_l1;
                    l1_s.filter = base_l0.filter;
                    routings.push((vec![base_l0, l1_s], vec![true, true], base_l0.filter));
                }
                if base_l1.filter.filt_enabled != 0 {
                    let mut l0_d = base_l0;
                    l0_d.filter = dry_f;
                    routings.push((vec![l0_d, base_l1], vec![false, true], base_l1.filter));
                }
                if routings.is_empty() {
                    let mut l0_d = base_l0;
                    l0_d.filter = dry_f;
                    let mut l1_d = base_l1;
                    l1_d.filter = dry_f;
                    routings.push((vec![l0_d, l1_d], vec![false, false], dry_f));
                }
                for (rl, rm_mask, sf) in routings {
                    let lv = eval_k_dry_shared(&dry_pair, &rl, &rm_mask, &sf);
                    if best_rm3_init.as_ref().is_none_or(|b| lv < b.0) {
                        best_rm3_init = Some((lv, rl, rm_mask, sf, dry_pair.clone()));
                    }
                }
            }

            if let Some((init_l, init_layers, init_mask, init_sf, init_dry)) = best_rm3_init {
                let (fin_l, fin_layers) = run_same_chip_sa(
                    init_layers,
                    init_mask,
                    init_sf,
                    init_l,
                    None,
                    Some(init_dry),
                    36,
                    0x5C30_AA03 ^ (base_l0.genome.ad as u64),
                    true,
                );
                let cmp_3v = if out.has_cross_3v != 0 { out.cross_3v_loss } else { f32::INFINITY };
                let rm_cap = if rm_l.is_finite() && rm_l > 0.0 { rm_l } else { f32::INFINITY };
                if fin_l.is_finite() && fin_l < best_2v_loss.min(base_1v_loss).min(rm_cap).min(cmp_3v) {
                    out.has_cross_3v = 1;
                    out.cross_3v_loss = fin_l;
                    out.cross_3v_genomes = [fin_layers[0].genome, fin_layers[1].genome, SidGenome::default()];
                    out.cross_3v_filters = [fin_layers[0].filter, fin_layers[1].filter, FilterSpec::default()];
                    out.cross_3v_detune_cents = [0.0, fin_layers[1].detune_cents, 0.0];
                    // LayerVol[2] == 0 marks a 2-layer RingMod(2V) + 1V SameChip3v result.
                    out.cross_3v_layer_vol = [fin_layers[0].vol, fin_layers[1].vol, 0];
                }
            }
        }
    }

    report_subprogress(SUBSTAGE_SAME_CHIP, 99, 1, 1, out.cross_3v_loss.min(out.cross_2v_loss).min(best_2v_loss));
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_same_chip_3v_combines_ringmod_2v_and_independent_1v() {
        let renderer = FastGt2SidRenderer::new(48000, false, 4);
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.35,
            velocity_dyn: 0.85,
        };
        let mut rm_g = SidGenome {
            ad: 0x06,
            sr: 0x44,
            gatetimer: 0x02,
            firstwave: 0xFF,
            ring_mod_ratio: 1.498,
            ..Default::default()
        };
        set_wt_rows_with_loop(&mut rm_g, &[(0x15, 0x00)], -1);
        let rm_f = FilterSpec::default();

        let mut body_g = SidGenome {
            ad: 0x08,
            sr: 0xC4,
            gatetimer: 0x02,
            firstwave: 0xFF,
            ..Default::default()
        };
        set_wt_rows_with_loop(&mut body_g, &[(0x11, 0x00)], -1);
        let body_f = FilterSpec::default();

        let (ref_mix, ep_max) = eval::render_cross_sid_mix(
            &[(&rm_g, Some(&rm_f), 0.0, 15), (&body_g, Some(&body_f), 0.0, 15)],
            &sample,
            &renderer,
            true,
        );
        let ref_feats = vec![compute_audio_features(
            &ref_mix,
            renderer.sr,
            sample.midi_pitch,
            Some(sample.gate_sec as f64),
            ep_max,
        )];
        let samples = [sample];
        let rm_only_loss = eval::eval_single_genome_ms_ex(
            &rm_g,
            &samples,
            &ref_feats,
            Some(&rm_f),
            2,
            4,
            0.0,
            &renderer,
            true,
            false,
        );

        let mut cross = CrossSidVariantsResult {
            has_cross_2v: 1,
            ..Default::default()
        };
        cross.cross_2v_genomes[0] = body_g;
        cross.cross_2v_genomes[1] = body_g;
        let opts = SearchOptions::default();

        let sc = optimize_melodic_same_chip_ex(
            &cross,
            rm_only_loss + 0.5,
            &samples,
            &ref_feats,
            4,
            0.0,
            &renderer,
            &opts,
            Some((&rm_g, &rm_f, rm_only_loss)),
        );
        assert_eq!(sc.has_cross_3v, 1, "expected SameChip3v RingMod+1V result");
        assert_eq!(sc.cross_3v_layer_vol[2], 0, "expected 2-layer RingMod+1V marker (LayerVol[2] == 0)");
        assert!(
            super::super::variants::genome_has_mod_bits(&sc.cross_3v_genomes[0]),
            "layer 0 should preserve RingMod/Sync bits"
        );
        assert!(
            !super::super::variants::genome_has_mod_bits(&sc.cross_3v_genomes[1]),
            "layer 1 should be an independent 1V voice without mod bits"
        );
        assert!(
            sc.cross_3v_loss < rm_only_loss,
            "expected SameChip3v RingMod+1V ({:.4}) to beat 2V RingMod alone ({:.4})",
            sc.cross_3v_loss,
            rm_only_loss
        );
    }
}

