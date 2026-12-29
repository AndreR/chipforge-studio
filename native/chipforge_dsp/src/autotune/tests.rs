use super::cross_sid::{build_blue_island_layer_seeds, build_cross_sid_candidate_library};
use super::eval::{
    canonicalize_dead_vibrato, eval_population_cached, is_pitched_tonal_layer, make_cross_filter,
    max_rendered_note_frames,
};
use super::seeds::set_wt_rows;
use super::variants::{compute_tonal_diff_compass, eval_multi_genome_filter_grid_verified_ms_ex};
use super::*;

fn has_ringmod_or_sync(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    for &w in g.wt_wave.iter().take(n) {
        if (0x10..0xF0).contains(&w) && (w & 0x06) != 0 {
            return true;
        }
    }
    g.firstwave < 0xFE && (g.firstwave & 0x06) != 0
}

#[test]
fn test_cross_sid_variants_layout_and_invariants() {
    let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
    assert_eq!(std::mem::size_of::<SidGenome>(), 108);
    assert_eq!(std::mem::size_of::<FilterSpec>(), 49);
    assert_eq!(std::mem::size_of::<CrossSidVariantsResult>(), 828);

    let sr = 22050u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    // Create a rich target using two stacked SID layers (saw + detuned filtered high pulse)
    // so cross-SID refinement runs cleanly on a non-trivial reference.
    let mut target_g1 = SidGenome {
        ad: 0x09,
        sr: 0x98,
        ..SidGenome::default()
    };
    set_wt_rows(&mut target_g1, &[(0x21, 0x00)]);

    let mut target_g2 = SidGenome {
        ad: 0x04,
        sr: 0x16,
        ..SidGenome::default()
    };
    set_wt_rows(&mut target_g2, &[(0x41, 0x0C)]);
    let target_f2 = make_cross_filter(0xA0, 0x80, 5);

    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.35,
        velocity_dyn: 0.8,
    };
    let (ref_wav, _ep) = render_cross_sid_mix(
        &[(&target_g1, None, 0.0, 15), (&target_g2, Some(&target_f2), 6.0, 6)],
        &sample,
        &renderer,
        false,
    );
    let ref_feat = compute_audio_features(&ref_wav, sr, sample.midi_pitch, Some(sample.gate_sec as f64), 1.0);

    let mut base_g1 = target_g1;
    // Include a ringmod bit on Layer 1 to verify layers 2/3 strip ringmod/sync even if cloned.
    base_g1.wt_wave[0] = 0x15;
    let base_f1 = FilterSpec::default();
    let opts = SearchOptions {
        max_inner_threads: 1,
        ..SearchOptions::default()
    };

    let res = refine_cross_sid_variants_with_buckets_ex(
        &base_g1,
        &base_f1,
        &[sample],
        &[ref_feat],
        1,
        0.0,
        &renderer,
        &opts,
        &[],
        &[],
        &[],
    );

    assert!(res.cross_2v_loss.is_finite(), "cross_2v_loss must be finite");
    assert!(res.cross_3v_loss.is_finite(), "cross_3v_loss must be finite");
    assert!(!has_ringmod_or_sync(&res.cross_2v_genomes[1]), "Layer 2 must not use ringmod/sync");
    assert!(!has_ringmod_or_sync(&res.cross_3v_genomes[1]), "3v Layer 2 must not use ringmod/sync");
    assert!(!has_ringmod_or_sync(&res.cross_3v_genomes[2]), "3v Layer 3 must not use ringmod/sync");
    for d in res.cross_2v_detune_cents {
        assert!(d.is_finite() && d.abs() <= 12.1);
    }
    for d in res.cross_3v_detune_cents {
        assert!(d.is_finite() && d.abs() <= 12.1);
    }
    for v in res.cross_2v_layer_vol {
        assert!((1..=15).contains(&v), "2v layer_vol out of 1..=15: {v}");
    }
    for v in res.cross_3v_layer_vol {
        assert!((1..=15).contains(&v), "3v layer_vol out of 1..=15: {v}");
    }
    assert_eq!(res.cross_2v_detune_cents[0], 0.0, "2v Chip 0 detune must stay anchored at 0.0");
    assert_eq!(res.cross_3v_detune_cents[0], 0.0, "3v Chip 0 detune must stay anchored at 0.0");

    // Verify 3-SID symmetric stereo panning: S=0 transient layer goes center (0%),
    // while two identical sustained layers pan symmetrically (-70% / +70%) => L/R RMS balanced!
    let mut sust_g = SidGenome {
        ad: 0x09,
        sr: 0xC8,
        ..SidGenome::default()
    };
    set_wt_rows(&mut sust_g, &[(0x21, 0x00)]);
    let mut trans_g = SidGenome {
        ad: 0x02,
        sr: 0x02, // S=0 short transient
        ..SidGenome::default()
    };
    set_wt_rows(&mut trans_g, &[(0x81, 0x00)]);
    let (st_wav, _) = render_cross_sid_mix_stereo(
        &[
            (&sust_g, None, 0.0, 15),
            (&sust_g, None, 0.0, 15),
            (&trans_g, None, 0.0, 15),
        ],
        &sample,
        &renderer,
        false,
    );
    let mut l_sq = 0.0f64;
    let mut r_sq = 0.0f64;
    for &[l, r] in st_wav.as_chunks::<2>().0 {
        l_sq += (l as f64) * (l as f64);
        r_sq += (r as f64) * (r as f64);
    }
    let l_rms = (l_sq / (st_wav.len() / 2) as f64).sqrt();
    let r_rms = (r_sq / (st_wav.len() / 2) as f64).sqrt();
    let ratio = (l_rms / r_rms.max(1e-9)).max(r_rms / l_rms.max(1e-9));
    assert!(ratio < 1.05, "Symmetric 3-SID stereo L/R RMS must match within 5%, got ratio={ratio}");
}

#[test]
fn test_autotune_cuda_stage2a_filter_grid_and_population_parity() {
    use rayon::prelude::*;
    let Some(_gpu_lease) = crate::cuda_backend::require_cuda_engine_or_skip(
        "test_autotune_cuda_stage2a_filter_grid_and_population_parity",
    ) else {
        return;
    };
    let sr = 22050u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    let mut target_g = SidGenome {
        ad: 0x09,
        sr: 0x88,
        ..SidGenome::default()
    };
    set_wt_rows(&mut target_g, &[(0x41, 0x00)]);
    let target_f = make_cross_filter(0x90, 0x60, 4);
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.25,
        velocity_dyn: 0.8,
    };
    let (ref_wav, _) = renderer.synthesize_genome_ex(
        &target_g,
        crate::sid_model::SynthNoteParams::new(
            sample.midi_pitch,
            sample.gate_sec as f64,
            sample.velocity_dyn as f64,
            1,
        ),
        Some(&target_f),
        true,
        false,
    );
    let ref_feat = compute_audio_features(
        &ref_wav,
        sr,
        sample.midi_pitch,
        Some(sample.gate_sec as f64),
        1.0,
    );

    // 1. Filter grid >= 384 specs exercises CUDA apply_filter_grid_batch_ex in eval_filter_grid_ex
    let mut filters = Vec::with_capacity(384);
    for i in 0..384 {
        let mode = [0x90u8, 0xA0, 0xC0][i % 3];
        let cut = (0x18 + (i % 16) * 12).min(0xE8) as u8;
        let res = ((i / 16) % 8) as u8;
        filters.push(make_cross_filter(mode, cut, res));
    }
    let grid_losses = eval_filter_grid_ex(
        &[sample],
        std::slice::from_ref(&ref_feat),
        &[target_g],
        &filters,
        1,
        0.0,
        &renderer,
        false,
        0,
    );
    assert_eq!(grid_losses.len(), 384);
    assert!(grid_losses.iter().all(|l| l.is_finite()));
    // Coprime stride 11 hits all 3 filter modes (0x90, 0xA0, 0xC0), cutoffs, and resonances
    let sampled_grid_indices: Vec<usize> = (0..384).step_by(11).collect();
    let sampled_pairs: Vec<(f32, f32)> = sampled_grid_indices
        .par_iter()
        .map(|&idx| {
            let gpu_l = grid_losses[idx];
            let cpu_l = eval_single_genome_ex(
                &target_g,
                &[sample],
                std::slice::from_ref(&ref_feat),
                Some(&filters[idx]),
                1,
                0.0,
                &renderer,
                false,
            );
            let diff = (gpu_l - cpu_l).abs();
            let rel = diff / cpu_l.abs().max(1.0);
            assert!(
                diff < 1e-4 || rel < 5e-3,
                "CUDA filter grid loss mismatch at idx={idx} (mode=0x{:02X}, cut=0x{:02X}, res={}): gpu={gpu_l} vs cpu={cpu_l} (diff={diff:.4}, rel={rel:.4})",
                filters[idx].filt_mode,
                filters[idx].filt_cutoff,
                filters[idx].filt_res,
            );
            (gpu_l, cpu_l)
        })
        .collect();
    let (gpu_s, cpu_s): (Vec<f32>, Vec<f32>) = sampled_pairs.into_iter().unzip();
    let grid_r = pearson_corr_f32(&gpu_s, &cpu_s);
    assert!(grid_r > 0.9999, "CUDA filter grid Pearson r={grid_r:.6} <= 0.9999");

    // 2. eval_population_cached with 384 unique genomes exercises CUDA render_fused_batch_ex
    let mut pop = Vec::with_capacity(384);
    for i in 0..384 {
        let mut g = target_g;
        g.pt_init = (0x0200 + (i * 4)) as u16;
        pop.push(g);
    }
    let mut cache = HashMap::new();
    let mut new_entries = Vec::new();
    let (best_g, best_l) = eval_population_cached(
        &pop,
        &mut cache,
        Some(&mut new_entries),
        &[sample],
        std::slice::from_ref(&ref_feat),
        Some(&target_f),
        1,
        1,
        0.0,
        &renderer,
        false,
        true,
    );
    assert_eq!(cache.len(), 384);
    assert_eq!(new_entries.len(), 384);
    let sampled_pop_indices: Vec<usize> = (0..384).step_by(29).collect();
    sampled_pop_indices.par_iter().for_each(|&idx| {
        let gpu_l = new_entries[idx].1;
        let cpu_l = eval_single_genome_ex(
            &pop[idx],
            &[sample],
            std::slice::from_ref(&ref_feat),
            Some(&target_f),
            1,
            0.0,
            &renderer,
            false,
        );
        assert!(
            (gpu_l - cpu_l).abs() < 1e-4,
            "CUDA population eval mismatch at idx={idx}: gpu={gpu_l} vs cpu={cpu_l}"
        );
        assert!(best_l <= gpu_l + 1e-6, "best_l={best_l} > pop[{idx}]={gpu_l}");
    });
    let cpu_best = eval_single_genome_ex(
        &best_g,
        &[sample],
        &[ref_feat],
        Some(&target_f),
        1,
        0.0,
        &renderer,
        false,
    );
    assert!(
        (best_l - cpu_best).abs() < 1e-4,
        "CUDA population best eval mismatch: gpu={} vs cpu={}",
        best_l,
        cpu_best
    );
}

#[test]
fn test_preferred_filter_grid_140_cuda_batch_and_modes() {
    use rayon::prelude::*;
    let Some(_gpu_lease) = crate::cuda_backend::require_cuda_engine_or_skip(
        "test_preferred_filter_grid_140_cuda_batch_and_modes",
    ) else {
        return;
    };
    let grid = build_preferred_filter_grid();
    assert_eq!(grid.len(), 171, "Expected 171-point preferred filter grid");
    assert!(grid.iter().any(|f| f.filt_mode == 0xB0), "Must include LP+BP (0xB0)");
    assert!(grid.iter().any(|f| f.filt_mode == 0xE0), "Must include HP+BP (0xE0)");
    assert!(grid.iter().any(|f| f.filt_env_step > 0), "Must include opening filter sweeps");
    assert!(grid.iter().any(|f| f.filt_res >= 12), "Must include 4-bit high resonance >= 12");

    let sr = 22050u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let mut bases = Vec::with_capacity(4);
    for &w in &[0x11u8, 0x21, 0x41, 0x61] {
        let mut g = SidGenome {
            ad: 0x09,
            sr: 0xA8,
            ..SidGenome::default()
        };
        set_wt_rows(&mut g, &[(w, 0x00)]);
        bases.push(g);
    }
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.25,
        velocity_dyn: 0.8,
    };
    let target_f = make_cross_filter(0xB0, 0x3C, 12);
    let (ref_wav, _) = renderer.synthesize_genome_ex(
        &bases[1],
        crate::sid_model::SynthNoteParams::new(
            sample.midi_pitch,
            sample.gate_sec as f64,
            sample.velocity_dyn as f64,
            1,
        ),
        Some(&target_f),
        true,
        false,
    );
    let ref_feat = compute_audio_features(
        &ref_wav,
        sr,
        sample.midi_pitch,
        Some(sample.gate_sec as f64),
        1.0,
    );

    assert_eq!(bases.len() * grid.len(), 684);
    let (scored, exact_verified) = eval_multi_genome_filter_grid_verified_ms_ex(
        &[sample],
        std::slice::from_ref(&ref_feat),
        &bases,
        &grid,
        1,
        0.0,
        &renderer,
        false,
        0,
        false,
    );
    assert_eq!(scored.len(), bases.len() * grid.len());
    let exact_verified = exact_verified.expect("Expected exact CUDA verification alongside analytic screening");
    assert!(!exact_verified.is_empty());

    // 1. Exact top-K verified GPU results must match CPU eval_single_genome_ex within 1e-4
    exact_verified.par_iter().for_each(|&(b_idx, f_idx, gpu_l)| {
        let f_opt = if grid[f_idx].filt_enabled != 0 {
            Some(&grid[f_idx])
        } else {
            None
        };
        let cpu_l = eval_single_genome_ex(
            &bases[b_idx],
            &[sample],
            std::slice::from_ref(&ref_feat),
            f_opt,
            1,
            0.0,
            &renderer,
            false,
        );
        assert!(
            (gpu_l - cpu_l).abs() < 1e-4,
            "Multi-genome CUDA verified parity mismatch (base={b_idx}, f_idx={f_idx}, mode=0x{:02X}): gpu={gpu_l} vs cpu={cpu_l}",
            grid[f_idx].filt_mode
        );
    });

    // 2. Analytic screening across stratified sample (all 4 bases + modes 0x90..0xE0 + sweeps + high-res + target)
    let mut check_indices: Vec<usize> = (0..scored.len()).step_by(19).collect();
    for mode in [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0] {
        if let Some(pos) = scored.iter().position(|&(_, f_i, _)| grid[f_i].filt_mode == mode) {
            if !check_indices.contains(&pos) {
                check_indices.push(pos);
            }
        }
    }
    assert!(
        scored
            .iter()
            .any(|&(b, f_i, _)| b == 1 && grid[f_i].filt_mode == 0xB0 && grid[f_i].filt_cutoff == 0x3C && grid[f_i].filt_res == 12),
        "Target (0xB0@0x3C res=12) must be in grid"
    );

    let analytic_vs_cpu: Vec<(f32, f32)> = check_indices
        .par_iter()
        .map(|&s_idx| {
            let (b_idx, f_idx, an_l) = scored[s_idx];
            assert!(an_l.is_finite() && an_l >= 0.0);
            let f_opt = if grid[f_idx].filt_enabled != 0 {
                Some(&grid[f_idx])
            } else {
                None
            };
            let cpu_l = eval_single_genome_ex(
                &bases[b_idx],
                &[sample],
                std::slice::from_ref(&ref_feat),
                f_opt,
                1,
                0.0,
                &renderer,
                false,
            );
            (an_l, cpu_l)
        })
        .collect();
    let (an_vals, cpu_vals): (Vec<f32>, Vec<f32>) = analytic_vs_cpu.into_iter().unzip();
    let an_r = pearson_corr_f32(&an_vals, &cpu_vals);
    assert!(
        an_r >= 0.96,
        "Multi-genome analytic filter grid correlation too low: r={an_r:.6}"
    );
}

fn pearson_corr_f32(a: &[f32], b: &[f32]) -> f64 {
    let n = a.len().min(b.len()) as f64;
    if n < 2.0 {
        return 1.0;
    }
    let ma = a.iter().map(|&v| v as f64).sum::<f64>() / n;
    let mb = b.iter().map(|&v| v as f64).sum::<f64>() / n;
    let (mut cov, mut va, mut vb) = (0.0f64, 0.0f64, 0.0f64);
    for (&x, &y) in a.iter().zip(b.iter()) {
        let dx = x as f64 - ma;
        let dy = y as f64 - mb;
        cov += dx * dy;
        va += dx * dx;
        vb += dy * dy;
    }
    cov / (va * vb).sqrt().max(1e-12)
}

#[test]
fn test_diff_spec_compass_and_blue_island_targeting() {
    let sr = 22050u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    let mut g_dark = SidGenome {
        ad: 0x09,
        sr: 0xB8,
        ..SidGenome::default()
    };
    set_wt_rows(&mut g_dark, &[(0x41, 0x00)]);
    let f_dark = make_cross_filter(0x90, 0x16, 2);

    let mut g_bright = SidGenome {
        ad: 0x09,
        sr: 0xB8,
        ..SidGenome::default()
    };
    set_wt_rows(&mut g_bright, &[(0x21, 0x13)]);
    let f_bright = make_cross_filter(0xA0, 0x70, 6);

    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.35,
        velocity_dyn: 0.8,
    };
    let (ref_wav, _) = render_cross_sid_mix(
        &[(&g_dark, Some(&f_dark), 0.0, 15), (&g_bright, Some(&f_bright), 0.0, 12)],
        &sample,
        &renderer,
        false,
    );
    let (cand_wav, _) = render_cross_sid_mix(
        &[(&g_dark, Some(&f_dark), 0.0, 15)],
        &sample,
        &renderer,
        false,
    );
    let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(0.35), 1.0);
    let cand_feat = compute_audio_features(&cand_wav, sr, 60, Some(0.35), 1.0);

    let compass = compute_tonal_diff_compass(&[ref_feat], &[cand_feat], false);
    assert!(
        compass.hf_bias_db < -3.0,
        "Expected negative HF bias when missing +19 BP overtone, got {}",
        compass.hf_bias_db
    );
    assert!(
        compass.blue_island_hz >= 1000.0,
        "Expected blue_island_hz >= 1000 Hz, got {}",
        compass.blue_island_hz
    );
    let seeds = build_blue_island_layer_seeds(&compass, &g_dark, 1);
    assert!(!seeds.is_empty(), "Blue-Island seeds must be non-empty");
    for grp in &seeds {
        assert!(!has_ringmod_or_sync(&grp.genome));
        assert_eq!(grp.role, 4);
    }

    // Verify Cross-SID vibrato synchronization on Chips 1 & 2 (pitched inherits, 0x81 noise does not)
    let mut g_vib = g_dark;
    g_vib.has_vib = 1;
    g_vib.vibdelay = 22;
    g_vib.vib_cmp = 0x86;
    g_vib.vib_shift = 4;
    let lib_vib = build_cross_sid_candidate_library(&g_vib, 1);
    let pitched_synced = lib_vib.iter().any(|grp| {
        is_pitched_tonal_layer(&grp.genome)
            && grp.genome.has_vib == 1
            && grp.genome.vibdelay == 22
            && grp.genome.vib_cmp == 0x86
            && grp.genome.vib_shift == 4
    });
    let noise_unsynced = lib_vib.iter().all(|grp| {
        is_pitched_tonal_layer(&grp.genome) || grp.genome.has_vib == 0
    });
    assert!(pitched_synced, "Pitched Cross-SID candidates should inherit Chip 0 vibrato");
    assert!(noise_unsynced, "Noise Cross-SID candidates must not inherit Chip 0 vibrato");
}

#[test]
fn test_with_silent_delay_multiframe_and_non_zero_empty_loss() {
    let mut g = SidGenome {
        ad: 0x09,
        sr: 0x98,
        ..SidGenome::default()
    };
    set_wt_rows(&mut g, &[(0x41, 0x00)]);

    let r1 = FastGt2SidRenderer::new(22050, false, 1);
    for d in 1u8..=3u8 {
        let gd = crate::sid_model::with_silent_delay(&g, d);
        assert_eq!(gd.wt_wave[0], 0xE0, "leading silent step must be 0xE0");
        assert!(gd.wt_len <= 16);
        let vf = r1.build_voice_frames(&gd, 60, 0.30, 1.0, 1, true, None, 0.0);
        for (f, &ctrl) in vf.frame_ctrl.iter().take(d as usize).enumerate() {
            assert_eq!(
                ctrl, 0x00,
                "delay={d}: frame {f} must be silent (ctrl=0x00), got {ctrl:#04x}",
            );
        }
        assert_eq!(
            vf.frame_ctrl[d as usize], 0x41,
            "delay={d}: frame {d} must start active waveform 0x41"
        );
    }

    let d18 = crate::sid_model::with_silent_delay(&g, 18);
    assert_eq!(d18.wt_wave[0], 0xE0);
    assert_eq!(d18.wt_wave[1], 0x0F); // 1 + 16 = 17
    assert_eq!(d18.wt_wave[2], 0x00); // + 1 = 18
    assert_eq!(d18.wt_wave[3], 0x41);
    assert_eq!(d18.wt_len, 4);

    let sr = 22050u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 4);
    let (wav_d18, _) = renderer.synthesize_genome_with_len_exact_ex(
        &d18, 60, 0.30, 1.0, 1, None, true, false, None, Some(0.40),
    );
    // At 4x (200 Hz, 5 ms/frame), 18 frames = 90 ms of leading silence before attack.
    let silent_samples = ((0.080 * sr as f64) as usize).min(wav_d18.len());
    let early_peak = wav_d18[..silent_samples].iter().fold(0.0f32, |m, &v| m.max(v.abs()));
    let late_peak = wav_d18[silent_samples..].iter().fold(0.0f32, |m, &v| m.max(v.abs()));
    assert!(early_peak < 1e-4, "Expected leading silence for 18-frame delay, got {early_peak}");
    assert!(late_peak > 0.05, "Expected audible note after 18-frame delay, got {late_peak}");

    // Empty / truncated candidate features must never return 0.0 loss for an audible reference.
    let ref_feat = compute_audio_features(&wav_d18, sr, 60, Some(0.30), 1.0);
    let empty_feat = compute_audio_features(&[], sr, 60, Some(0.30), 1.0);
    let loss_empty = crate::loss::compute_patch_loss_ms(&[ref_feat], &[empty_feat], &g, &[1.0], 0.0, 4);
    assert!(loss_empty >= 9.9, "Expected high fallback loss when cand has <2 frames, got {loss_empty}");
}

#[test]
fn test_unified_pbt_funnel_and_reanchor_helpers() {
    let (cp, grace) = funnel_checkpoints(100);
    assert_eq!(cp, [30, 50, 70]);
    assert_eq!(grace, 5);

    let (plateau, explore, sig) = sa_patience_params(100);
    assert_eq!((plateau, explore, sig), (50, 50, 25));

    // 6 restarts: indices 0,1 are donors; index 5 is stagnant & >1.15x behind -> kicked;
    // index 4 is behind but still improving (no_improve < grace) -> spared.
    let active = vec![
        (0usize, 0.20f32, 0usize),
        (1, 0.22, 1),
        (2, 0.24, 10),
        (3, 0.26, 2),
        (4, 0.50, 2),
        (5, 0.80, 7),
    ];
    let (donors, laggards) = select_funnel_laggards(&active, grace);
    assert_eq!(donors, vec![0, 1]);
    assert_eq!(laggards, vec![5]);

    // When <= 3 restarts remain, funnel never shrinks below 3 active.
    let small = vec![(0, 0.20, 0), (1, 0.25, 10), (2, 0.90, 20)];
    let (_, small_laggards) = select_funnel_laggards(&small, grace);
    assert!(small_laggards.is_empty());

    // Branch re-anchoring picks distinct top candidates in round-robin order.
    let top = vec![(0.15f32, 10u32), (0.18, 20u32), (0.21, 30u32)];
    let r0 = select_reanchor_candidate(&10u32, 0.15, &10u32, &top, 0, |x| *x as u64);
    let r1 = select_reanchor_candidate(&10u32, 0.15, &10u32, &top, 1, |x| *x as u64);
    assert_eq!(r0, Some((0.18, 20)));
    assert_eq!(r1, Some((0.21, 30)));
}

#[test]
fn test_canonicalize_dead_vibrato_and_max_rendered_frames() {
    let samples = [NoteSample {
        midi_pitch: 38,
        gate_sec: 0.18,
        velocity_dyn: 0.8,
    }];
    // Without ref_feats exact duration, total = 0.18 + 0.45 = 0.63s -> 126 frames at 4x (200 Hz).
    let max_nf = max_rendered_note_frames(&samples, &[], 4);
    assert_eq!(max_nf, 126);

    // vibdelay == max_nf is kept (could still trigger on the final tick).
    let mut g_live = SidGenome {
        has_vib: 1,
        vibdelay: max_nf as u8,
        vib_cmp: 40,
        vib_shift: 2,
        ..SidGenome::default()
    };
    canonicalize_dead_vibrato(&mut g_live, max_nf);
    assert_eq!(g_live.has_vib, 1);
    assert_eq!(g_live.vibdelay, max_nf as u8);

    // vibdelay > max_nf executes 0 times -> canonicalized to clean no-vibrato.
    let mut g_dead = g_live;
    g_dead.vibdelay = (max_nf + 1) as u8;
    canonicalize_dead_vibrato(&mut g_dead, max_nf);
    assert_eq!((g_dead.has_vib, g_dead.vibdelay, g_dead.vib_cmp, g_dead.vib_shift), (0, 0, 0, 0));

    // Leftover vibdelay without has_vib also clears cleanly when > max_nf.
    let mut g_leftover = SidGenome {
        has_vib: 0,
        vibdelay: (max_nf + 10) as u8,
        ..SidGenome::default()
    };
    canonicalize_dead_vibrato(&mut g_leftover, max_nf);
    assert_eq!((g_leftover.has_vib, g_leftover.vibdelay, g_leftover.vib_cmp, g_leftover.vib_shift), (0, 0, 0, 0));
}

#[test]
fn test_physical_vibrato_to_gt2_invariants() {
    for ms in [0i32, 1, 2, 4] {
        for &hz in &[1.5f32, 2.5, 4.0, 5.5, 7.0, 9.0, 12.0] {
            for &depth in &[6.0f32, 15.0, 30.0, 50.0, 75.0, 95.0] {
                let (vc, vs) = super::eval::physical_vibrato_to_gt2(hz, depth, ms);
                assert_eq!(vc & 1, 0, "vib_cmp must be even (ms={ms}, hz={hz}, depth={depth}, vc={vc})");
                assert!((2..=0x7E).contains(&vc), "vib_cmp out of range: {vc}");
                assert!((2..=7).contains(&vs), "vib_shift out of range: {vs}");
                let (_rec_hz, rec_depth) = super::eval::gt2_to_physical_vibrato(vc, vs, ms);
                assert!(
                    rec_depth <= 135.0,
                    "4x/2x/1x depth blowup detected: ms={ms}, hz={hz}, depth={depth} -> vc={vc}, vs={vs}, rec_depth={rec_depth:.1}ct"
                );
            }
        }
    }
}

#[test]
fn test_full_span_roughness_detects_release_tail_flicker() {
    let sr = 24000u32;
    let gate_sec = 0.18f64;
    let total_sec = 0.55f64;
    let renderer = FastGt2SidRenderer::new(sr, false, 4);

    let mut clean = SidGenome {
        ad: 0x18,
        sr: 0x8A,
        firstwave: 0x41,
        wt_len: 1,
        ..SidGenome::default()
    };
    clean.wt_wave[0] = 0x41;
    clean.wt_note[0] = 0x00;
    clean.wt_loop = 0;

    let mut flicker = clean;
    flicker.wt_len = 2;
    flicker.wt_wave[0] = 0x41;
    flicker.wt_note[0] = 0x00;
    flicker.wt_wave[1] = 0x71;
    flicker.wt_note[1] = 0x00;
    flicker.wt_loop = 0;

    let (w_clean, _) = renderer.synthesize_genome_with_len_exact_ex(
        &clean, 60, gate_sec, 1.0, 1, None, true, false, None, Some(total_sec),
    );
    let (w_flicker, _) = renderer.synthesize_genome_with_len_exact_ex(
        &flicker, 60, gate_sec, 1.0, 1, None, true, false, None, Some(total_sec),
    );

    let f_clean = compute_audio_features(&w_clean, sr, 60, Some(gate_sec), 1.0);
    let f_flicker = compute_audio_features(&w_flicker, sr, 60, Some(gate_sec), 1.0);

    assert!(
        f_flicker.spec_roughness > f_clean.spec_roughness,
        "Expected 0x41<->0x71 flicker loop to increase full-span spec_roughness (clean={:.4}, flicker={:.4})",
        f_clean.spec_roughness,
        f_flicker.spec_roughness
    );
}

#[test]
fn test_autotune_eval_helpers_and_cross_matrix_buckets() {
    let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
    let sr = 24_000_u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    let mut g1 = SidGenome {
        ad: 0x08,
        sr: 0xF0,
        firstwave: 0x09,
        wt_len: 1,
        ..Default::default()
    };
    g1.wt_wave[0] = 0x21;
    let mut g2 = g1;
    g2.wt_wave[0] = 0x41;
    g2.pt_init = 0x0600;

    let f1 = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x78,
        filt_res: 0x03,
        filt_voice_mask: 0x01,
        ..Default::default()
    };
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.20,
        velocity_dyn: 1.0,
    };
    let (w_ref, ep_ref) = renderer.synthesize_genome_with_len_exact_ex(
        &g1, 60, 0.20, 1.0, 1, Some(&f1), true, false, None, Some(0.32),
    );
    let rf = compute_audio_features(&w_ref, sr, 60, Some(0.20), ep_ref);

    // 1. eval_single_genome_ms_ex_with_fine_am
    let cfg = super::EvalGenomeMsConfig {
        voices_mode: 1,
        multispeed: 1,
        brightness: 0.5,
        aa_decimation: false,
        fast_f1: false,
    };
    let l_self = super::eval::eval_single_genome_ms_ex_with_fine_am(
        &g1, &[sample], std::slice::from_ref(&rf), Some(&f1), &renderer, cfg,
    );
    let l_other = super::eval::eval_single_genome_ms_ex_with_fine_am(
        &g2, &[sample], std::slice::from_ref(&rf), None, &renderer, cfg,
    );
    assert!(l_self.is_finite() && l_self < 0.05, "self loss must be ~0, got {l_self}");
    assert!(l_other > l_self + 0.1, "different waveform loss must exceed self loss: {l_other} vs {l_self}");

    // 2. eval_genome_filter_pairs_ms_ex
    let pair_losses = super::eval::eval_genome_filter_pairs_ms_ex(
        &[(g1, f1), (g2, FilterSpec::default())],
        &[sample],
        std::slice::from_ref(&rf),
        1,
        1,
        0.5,
        &renderer,
        false,
        false,
        false,
    );
    assert_eq!(pair_losses.len(), 2);
    assert!(pair_losses[0] < 0.05);
    assert!(pair_losses[1] > pair_losses[0]);

    // 3. render_cross_sid_mix_exact
    let (mix_wav, mix_ep) = super::eval::render_cross_sid_mix_exact(
        &[(&g1, Some(&f1), 0.0, 12), (&g2, None, 5.0, 8)],
        &sample,
        &renderer,
        false,
        Some(0.32),
    );
    assert!(!mix_wav.is_empty() && mix_ep > 0.0);
    assert!(mix_wav.iter().any(|&v| v.abs() > 0.05));

    // 4. eval_cross_matrix_buckets_ms_ex
    let samples_arr = [sample];
    let feats_arr = [rf];
    let targets = vec![(0usize, &samples_arr[..], &feats_arr[..], 0.5f32)];
    let tiers = vec![
        (vec![(&g1, Some(&f1), 0.0f32, 15u8)], 1i32),
        (vec![(&g1, Some(&f1), 0.0f32, 12u8), (&g2, None, 4.0f32, 8u8)], 1i32),
    ];
    let mut out = vec![f32::NAN; tiers.len() * targets.len()];
    super::eval::eval_cross_matrix_buckets_ms_ex(
        &targets,
        targets.len(),
        &tiers,
        1,
        &renderer,
        false,
        false,
        &mut out,
    );
    assert!(out.iter().all(|v| v.is_finite() && *v >= 0.0), "cross matrix outputs must be finite: {out:?}");
    assert!(out[0] < 0.05, "matching 1V tier must have near-zero matrix loss: {}", out[0]);
}

#[test]
fn test_search_1v_top_k_coord_polish_boundary_stats_and_seeds() {
    use rand::rngs::SmallRng;
    use rand::SeedableRng;

    let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
    let sr = 24_000_u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    let mut g_target = SidGenome {
        ad: 0x09,
        sr: 0xC6,
        firstwave: 0x09,
        wt_len: 1,
        ..Default::default()
    };
    g_target.wt_wave[0] = 0x41;
    g_target.pt_init = 0x0600;

    let (w_ref, ep_ref) = renderer.synthesize_genome_with_len_exact_ex(
        &g_target, 60, 0.22, 1.0, 1, None, true, false, None, Some(0.35),
    );
    let rf = compute_audio_features(&w_ref, sr, 60, Some(0.22), ep_ref);
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.22,
        velocity_dyn: 1.0,
    };

    // 1. mutate_genome & generate_random_genome
    let mut rng = SmallRng::seed_from_u64(42);
    let opts = SearchOptions {
        enable_aa_decimation: 0,
        max_inner_threads: 1,
        ..Default::default()
    };
    let rand_g = generate_random_genome(&mut rng, &g_target, 1, &opts);
    assert!(rand_g.wt_len >= 1 && rand_g.wt_len <= 16);
    let mut_g = mutate_genome(&g_target, &mut rng, 0.6, 1);
    assert!(mut_g.wt_len >= 1 && mut_g.wt_len <= 16);

    // 2. optimize_instrument_sa_top_k
    let (init_l, best_l, best_g, top_k) = optimize_instrument_sa_top_k(
        &[sample],
        std::slice::from_ref(&rf),
        &rand_g,
        None,
        10,
        0xCAFE_1234,
        1,
        1,
        0.5,
        &renderer,
        &opts,
        3,
    );
    assert!(init_l.is_finite() && best_l.is_finite());
    assert!(best_l <= init_l + 1e-6);
    assert!(!top_k.is_empty() && top_k.len() <= 3);

    // 3. focused_48k_coord_polish preserves/improves loss monotonically
    let renderer_48k = FastGt2SidRenderer::new(48_000, false, 1);
    let (w_ref48, ep_ref48) = renderer_48k.synthesize_genome_with_len_exact_ex(
        &g_target, 60, 0.22, 1.0, 1, None, true, true, None, Some(0.35),
    );
    let rf48 = compute_audio_features(&w_ref48, 48_000, 60, Some(0.22), ep_ref48);
    let mut g_perturbed = best_g;
    g_perturbed.ad = 0x55;
    let init_48 = eval_single_genome_ms_ex(
        &g_perturbed, &[sample], std::slice::from_ref(&rf48), None, 1, 1, 0.5, &renderer_48k, true, false,
    );
    let opts_48 = SearchOptions {
        enable_aa_decimation: 1,
        max_inner_threads: 1,
        ..Default::default()
    };
    let (polished_l, polished_g) = focused_48k_coord_polish(
        g_perturbed,
        init_48,
        &[sample],
        &[rf48],
        None,
        1,
        1,
        0.5,
        &renderer_48k,
        &opts_48,
    );
    assert!(polished_l.is_finite() && polished_l <= init_48 + 1e-6);
    assert!(polished_g.wt_len >= 1);

    // 4. compute_2note_boundary_stats detects clean continuous vs sharp dip boundary
    let n48 = 48_000_usize; // 1.0 s total, dur_sec = 0.50 s boundary
    let cont_wav: Vec<f32> = (0..n48)
        .map(|i| 0.4 * (std::f32::consts::TAU * 440.0 * (i as f32) / 48_000.0).sin())
        .collect();
    let mut dipped_wav = cont_wav.clone();
    for s in &mut dipped_wav[(n48 / 2 - 720)..(n48 / 2 + 720)] {
        *s *= 0.02;
    }
    let s_cont = compute_2note_boundary_stats(&cont_wav, 48_000, 0.50, Some(69), None);
    let s_dip = compute_2note_boundary_stats(&dipped_wav, 48_000, 0.50, Some(69), None);
    assert!(s_cont.0.is_finite() && s_dip.0.is_finite());
    assert!(
        s_dip.0 < s_cont.0 * 0.25,
        "dip_rms at boundary must drop sharply vs continuous signal: dip={}, cont={}",
        s_dip.0,
        s_cont.0
    );
}

#[test]
fn test_discover_greenfield_2v3v_batch_returns_valid_multi_hits() {
    let sr = 24_000_u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    let mut g1 = SidGenome {
        ad: 0x08,
        sr: 0xF0,
        firstwave: 0x09,
        wt_len: 1,
        ..Default::default()
    };
    g1.wt_wave[0] = 0x21;
    let mut g2 = g1;
    g2.wt_wave[0] = 0x41;
    g2.pt_init = 0x0500;
    let extra_seeds = vec![
        (g1, FilterSpec::default()),
        (g2, FilterSpec::default()),
    ];

    let (w_mix, ep_mix) = render_cross_sid_mix_exact(
        &[(&g1, None, 0.0, 12), (&g2, None, 0.0, 9)],
        &NoteSample {
            midi_pitch: 60,
            gate_sec: 0.22,
            velocity_dyn: 1.0,
        },
        &renderer,
        false,
        Some(0.35),
    );
    let feat = compute_audio_features(&w_mix, sr, 60, Some(0.22), ep_mix);
    let sig444 = pack_erb_sig444(&feat);

    // Empty / invalid guard
    assert!(discover_greenfield_2v3v_batch(
        &extra_seeds,
        super::DiscoverBatchConfig {
            seed_base: 0,
            batch_count: 0,
            anchor_pitch: 60,
            is_drum: false,
            gate_sec: 0.22,
            total_sec: 0.35,
            sr,
            is_6581: false,
            multispeed: 1,
        },
        super::DiscoverTargets {
            sigs_444: &sig444,
            num_targets: 0,
            score_threshold: 100.0,
            max_hits: 4,
        },
    ).is_empty());

    let hits = discover_greenfield_2v3v_batch(
        &extra_seeds,
        super::DiscoverBatchConfig {
            seed_base: 0,
            batch_count: 0,
            anchor_pitch: 60,
            is_drum: false,
            gate_sec: 0.22,
            total_sec: 0.35,
            sr,
            is_6581: false,
            multispeed: 1,
        },
        super::DiscoverTargets {
            sigs_444: &sig444,
            num_targets: 1,
            score_threshold: 100.0,
            max_hits: 6,
        },
    );
    assert!(!hits.is_empty(), "expected at least one DiscoverMultiHit for 2-layer mix target");
    for h in &hits {
        assert_eq!(h.target_idx, 0);
        assert!(h.score.is_finite() && h.score <= 100.0);
        assert!(h.voices == 2 || h.voices == 3);
        assert!((1..=15).contains(&h.vol2));
        if h.voices == 3 {
            assert!((1..=15).contains(&h.vol3));
        }
        assert_ne!(h.combo_hash, 0);
    }
}

#[test]
fn pt_table_search_guarded_and_improves_dynamic_pw_burst() {
    // Non-pulse waveforms must emit zero PT table candidates.
    for wave in [0x11u8, 0x21u8, 0x81u8] {
        let mut g_np = SidGenome { wt_len: 1, wt_loop: -1, ..Default::default() };
        g_np.wt_wave[0] = wave;
        let mut out = Vec::new();
        super::search_1v::push_coord_pt_table_cands(&g_np, 1, 12, &mut out);
        assert!(out.is_empty(), "non-pulse wave 0x{wave:02X} must not generate PT table candidates");
    }

    // Pulse waveform with pt_len == 0 emits valid 2-4 row PT burst/loop candidates (no 0x00 stall, no 0xFF).
    let mut g_pulse = SidGenome {
        ad: 0x08,
        sr: 0xB6,
        firstwave: 0x09,
        wt_len: 1,
        wt_loop: -1,
        pt_init: 0x0400,
        ..Default::default()
    };
    g_pulse.wt_wave[0] = 0x41;
    let mut burst_cands = Vec::new();
    super::search_1v::push_coord_pt_table_cands(&g_pulse, 1, 12, &mut burst_cands);
    assert!(!burst_cands.is_empty());
    for (_, c) in &burst_cands {
        assert!((2..=4).contains(&c.pt_len));
        for &bl in &c.pt_l[..(c.pt_len as usize)] {
            assert_ne!(bl, 0x00, "PT row must never stall with 0x00");
            assert_ne!(bl, 0xFF, "PT row must never embed premature 0xFF terminator");
        }
    }

    // Synthetic dynamic PW burst target: narrow start jumping sharply to wide PW.
    let sr = 24000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let mut target_g = g_pulse;
    target_g.pt_len = 4;
    target_g.pt_loop = 0;
    target_g.pt_l[..4].copy_from_slice(&[0x82, 0x04, 0x87, 0x04]);
    target_g.pt_r[..4].copy_from_slice(&[0x00, 0x00, 0x00, 0x00]);
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.30,
        velocity_dyn: 1.0,
    };
    let (target_wav, target_ep, target_rp) = super::eval::render_cross_sid_mix_exact_with_peak(
        &[(&target_g, None, 0.0, 15)],
        &sample,
        &renderer,
        false,
        None,
    );
    let ref_feat = compute_audio_features_with_peak(
        &target_wav,
        sr,
        60,
        Some(0.30),
        target_ep,
        Some(target_rp),
        RESID_PATCH_FLAG_IS_REF,
    );
    let samples = [sample];
    let ref_feats = [ref_feat];
    let opts = SearchOptions::default();

    let mut eval_cache = HashMap::new();
    let init_loss = eval_single_genome_ms_ex(
        &g_pulse,
        &samples,
        &ref_feats,
        None,
        1,
        1,
        0.0,
        &renderer,
        false,
        false,
    );
    eval_cache.insert(genome_cache_key(&g_pulse, 1, 1), init_loss);
    let (best_loss, best_g) = super::search_1v::coordinate_descent_polish(
        g_pulse,
        init_loss,
        &mut eval_cache,
        &samples,
        &ref_feats,
        None,
        1,
        1,
        0.0,
        &renderer,
        &opts,
        false,
    );
    assert!(
        best_loss < init_loss,
        "coord polish must improve dynamic PW burst loss (init={init_loss}, best={best_loss})"
    );
    assert!(
        best_g.pt_len > 0,
        "coord polish must unlock multi-row PT (pt_len={})",
        best_g.pt_len
    );
}

#[test]
fn test_early_gateoff_wt_stepper_and_renderer_hardware_release() {
    let sr = 24000u32;

    // 1. Standard HR (firstwave = 0x09) with 0x41 -> 0x04 delay (5 ticks) -> 0x40 (GateOff)
    // Exact frame schedule: f=0: 0x09, f=1: 0x41, f=2..=6: 0x41 (5 ticks), f=7..: 0x40!
    let renderer_1x = FastGt2SidRenderer::new(sr, false, 1);
    let mut g_off = SidGenome {
        ad: 0x00,
        sr: 0xF5, // S=15, R=5 (~168 ms full release)
        firstwave: 0x09,
        gatetimer: 0x02,
        pt_init: 0x0800,
        max_gate_sec: 0.75,
        ..SidGenome::default()
    };
    set_wt_rows(&mut g_off, &[(0x41, 0x00), (0x04, 0x80), (0x40, 0x80)]);
    let vf = renderer_1x.build_voice_frames_ex(&g_off, 60, 0.80, 1.0, 1, true, None, None, 0.0);
    assert_eq!(vf.frame_ctrl[0], 0x09);
    for (f, &ctrl) in vf.frame_ctrl.iter().enumerate().take(7).skip(1) {
        assert_eq!(ctrl, 0x41, "expected gated-on 0x41 at frame {f}");
    }
    for (f, &ctrl) in vf.frame_ctrl.iter().enumerate().skip(7) {
        assert_eq!(ctrl, 0x40, "expected gated-off 0x40 at frame {f}");
    }
    assert_eq!(g_off.max_gate_sec, 0.75, "MaxGateSec must stay untouched");

    // Verify hardware Release actually attenuates the rendered waveform well before note gate-off.
    let mut g_hold = g_off;
    set_wt_rows(&mut g_hold, &[(0x41, 0x00)]);
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.80,
        velocity_dyn: 1.0,
    };
    let (wav_off, _, _) = super::eval::render_cross_sid_mix_exact_with_peak(
        &[(&g_off, None, 0.0, 15)],
        &sample,
        &renderer_1x,
        false,
        None,
    );
    let (wav_hold, _, _) = super::eval::render_cross_sid_mix_exact_with_peak(
        &[(&g_hold, None, 0.0, 15)],
        &sample,
        &renderer_1x,
        false,
        None,
    );
    let s0 = (0.55 * sr as f64) as usize;
    let s1 = (0.72 * sr as f64) as usize;
    let rms_of = |w: &[f32]| -> f32 {
        let sl = &w[s0.min(w.len())..s1.min(w.len())];
        (sl.iter().map(|&v| v * v).sum::<f32>() / sl.len().max(1) as f32).sqrt()
    };
    let rms_off = rms_of(&wav_off);
    let rms_hold = rms_of(&wav_hold);
    assert!(
        rms_hold > 0.05 && rms_off < rms_hold * 0.05,
        "early GateOff WT row must trigger hardware Release before note gate-off (rms_off={rms_off}, rms_hold={rms_hold})"
    );

    // 2. No-HR (firstwave = 0xFF) sawtooth 0x21 -> delay -> 0x20 at multispeed 2x
    let renderer_2x = FastGt2SidRenderer::new(sr, false, 2);
    let mut g_2x = SidGenome {
        ad: 0x00,
        sr: 0xF4,
        firstwave: 0xFF,
        gatetimer: 0x82,
        ..SidGenome::default()
    };
    set_wt_rows(&mut g_2x, &[(0x21, 0x00), (0x05, 0x80), (0x20, 0x80)]);
    let vf_2x = renderer_2x.build_voice_frames_ex(&g_2x, 60, 0.40, 1.0, 1, true, None, None, 0.0);
    // f=0: 0x21, f=1..=6: 0x21 (6 ticks for 0x05), f=7..: 0x20
    assert_eq!(vf_2x.frame_ctrl[0], 0x21);
    assert_eq!(vf_2x.frame_ctrl[6], 0x21);
    assert_eq!(vf_2x.frame_ctrl[7], 0x20);
}

#[test]
fn test_push_coord_early_gateoff_cands_trigger_invariants_and_loss() {
    let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
    let sr = 24000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.80,
        velocity_dyn: 1.0,
    };

    // 1. Flat steady sustained reference must emit ZERO early GateOff candidates.
    let mut flat_g = SidGenome {
        ad: 0x00,
        sr: 0xF4,
        firstwave: 0x09,
        pt_init: 0x0800,
        ..SidGenome::default()
    };
    set_wt_rows(&mut flat_g, &[(0x41, 0x00)]);
    let (flat_wav, flat_ep, flat_rp) = super::eval::render_cross_sid_mix_exact_with_peak(
        &[(&flat_g, None, 0.0, 15)],
        &sample,
        &renderer,
        false,
        None,
    );
    let flat_feat = compute_audio_features_with_peak(
        &flat_wav,
        sr,
        60,
        Some(0.80),
        flat_ep,
        Some(flat_rp),
        RESID_PATCH_FLAG_IS_REF,
    );
    let mut flat_out = Vec::new();
    super::search_1v::push_coord_early_gateoff_cands(
        &flat_g,
        &[sample],
        &[flat_feat],
        1,
        13,
        &mut flat_out,
    );
    assert!(
        flat_out.is_empty(),
        "flat sustained reference must emit 0 early GateOff candidates, got {}",
        flat_out.len()
    );

    // 2. Decaying synthetic target with early GateOff at frame 7, S=15, R=6.
    let mut target_g = SidGenome {
        ad: 0x00,
        sr: 0xF6,
        firstwave: 0x09,
        gatetimer: 0x02,
        pt_init: 0x0800,
        max_gate_sec: -1.0,
        ..SidGenome::default()
    };
    set_wt_rows(&mut target_g, &[(0x41, 0x00), (0x04, 0x80), (0x40, 0x80)]);
    let (target_wav, target_ep, target_rp) = super::eval::render_cross_sid_mix_exact_with_peak(
        &[(&target_g, None, 0.0, 15)],
        &sample,
        &renderer,
        false,
        None,
    );
    let target_feat = compute_audio_features_with_peak(
        &target_wav,
        sr,
        60,
        Some(0.80),
        target_ep,
        Some(target_rp),
        RESID_PATCH_FLAG_IS_REF,
    );

    // Baseline non-GateOff decaying candidate (S=0, D=7, R=0) with MaxGateSec sentinel.
    let mut base_g = SidGenome {
        ad: 0x07,
        sr: 0x00,
        firstwave: 0x09,
        gatetimer: 0x02,
        pt_init: 0x0800,
        max_gate_sec: 0.42,
        ..SidGenome::default()
    };
    set_wt_rows(&mut base_g, &[(0x41, 0x00)]);
    let mut cands = Vec::new();
    super::search_1v::push_coord_early_gateoff_cands(
        &base_g,
        &[sample],
        std::slice::from_ref(&target_feat),
        1,
        13,
        &mut cands,
    );
    assert!(
        !cands.is_empty(),
        "decaying reference on long sustained gate must emit early GateOff candidates"
    );
    for (_, c) in &cands {
        assert!(c.wt_len <= 16, "wt_len must stay <= 16");
        assert_eq!(c.wt_loop, -1, "early GateOff must never sit inside a WT loop");
        assert_eq!(c.max_gate_sec, 0.42, "max_gate_sec must remain strictly untouched");
        let last = c.wt_len as usize - 1;
        assert_eq!(c.wt_wave[last], 0x40, "expected trailing 0x40 GateOff row");
        assert_eq!(c.wt_note[last], 0x80, "expected 0x80 unchanged-pitch note on GateOff row");
    }

    // Verify loss strictly improves over the non-GateOff baseline.
    let base_loss = eval_single_genome_ms_ex(
        &base_g,
        &[sample],
        std::slice::from_ref(&target_feat),
        None,
        1,
        1,
        0.0,
        &renderer,
        false,
        false,
    );
    let cand_genomes: Vec<SidGenome> = cands.iter().map(|&(_, g)| g).collect();
    let mut eval_cache = HashMap::new();
    let (best_cand, best_loss) = eval_population_cached(
        &cand_genomes,
        &mut eval_cache,
        None,
        &[sample],
        std::slice::from_ref(&target_feat),
        None,
        1,
        1,
        0.0,
        &renderer,
        false,
        false,
    );
    assert!(
        best_loss < base_loss,
        "early GateOff candidate must improve loss on decaying target (base={base_loss}, best={best_loss})"
    );
    assert_eq!(best_cand.wt_wave[(best_cand.wt_len - 1) as usize], 0x40);

    // 3. Verify multispeed proportional scaling (0.5x / 1x / 2x / 4x)
    let min_off_tick = |ms: i32| -> usize {
        let mut out = Vec::new();
        super::search_1v::push_coord_early_gateoff_cands(
            &base_g,
            &[sample],
            std::slice::from_ref(&target_feat),
            ms,
            13,
            &mut out,
        );
        assert!(!out.is_empty(), "expected candidates at ms={ms}");
        let g = out[0].1;
        let mut ticks = usize::from(g.firstwave < 0xFE);
        for &w in &g.wt_wave[..(g.wt_len as usize - 1)] {
            ticks += if (0x00..=0x0F).contains(&w) { (w as usize) + 1 } else { 1 };
        }
        ticks
    };
    let t_05x = min_off_tick(0);
    let t_1x = min_off_tick(1);
    let t_2x = min_off_tick(2);
    let t_4x = min_off_tick(4);
    assert!(
        t_05x < t_1x && t_1x < t_2x && t_2x < t_4x,
        "GateOff ticks must scale with ms_scale (0.5x={t_05x}, 1x={t_1x}, 2x={t_2x}, 4x={t_4x})"
    );

    // 4. Preserve 0xF5 / 0xF6 / 0xF7 commands & clamp_cmd_setsr_invariant; skip after 0xF8/0xFE.
    let mut cmd_g = SidGenome {
        ad: 0x00,
        sr: 0x86,
        firstwave: 0x09,
        pt_init: 0x0800,
        ..SidGenome::default()
    };
    set_wt_rows(&mut cmd_g, &[(0xF5, 0x01), (0xF6, 0xF4), (0xF7, 0x41)]);
    let mut cmd_out = Vec::new();
    super::search_1v::push_coord_early_gateoff_cands(
        &cmd_g,
        &[sample],
        std::slice::from_ref(&target_feat),
        1,
        13,
        &mut cmd_out,
    );
    assert!(!cmd_out.is_empty());
    for (_, c) in &cmd_out {
        assert_eq!((c.wt_wave[0], c.wt_note[0]), (0xF5, 0x01));
        assert_eq!(c.wt_wave[1], 0xF6);
        assert!((c.wt_note[1] >> 4) <= 4, "clamp_cmd_setsr_invariant must clamp 0xF6 S nibble");
        assert_eq!((c.wt_wave[2], c.wt_note[2]), (0xF7, 0x41));
        assert_eq!(c.wt_wave[(c.wt_len - 1) as usize], 0x40);
        assert_eq!(c.wt_loop, -1);
    }

    let mut jump_g = base_g;
    set_wt_rows(&mut jump_g, &[(0x41, 0x00), (0xF8, 0x01)]);
    let mut jump_out = Vec::new();
    super::search_1v::push_coord_early_gateoff_cands(
        &jump_g,
        &[sample],
        std::slice::from_ref(&target_feat),
        1,
        13,
        &mut jump_out,
    );
    assert!(jump_out.is_empty(), "must never append unreachable GateOff rows after 0xF8 jump");

    // 4b. Never flatten a looped WT (wt_loop >= 0) or truncate rows after an existing GateOff (oi + 1 < wt_len).
    let mut looped_g = base_g;
    looped_g.wt_loop = 0;
    let mut looped_out = Vec::new();
    super::search_1v::push_coord_early_gateoff_cands(
        &looped_g,
        &[sample],
        std::slice::from_ref(&target_feat),
        1,
        13,
        &mut looped_out,
    );
    assert!(looped_out.is_empty(), "must emit 0 candidates when wt_loop >= 0");

    let mut reattack_g = base_g;
    set_wt_rows(
        &mut reattack_g,
        &[(0x41, 0x00), (0x04, 0x80), (0x40, 0x80), (0x02, 0x80), (0x41, 0x00)],
    );
    let mut reattack_out = Vec::new();
    super::search_1v::push_coord_early_gateoff_cands(
        &reattack_g,
        &[sample],
        std::slice::from_ref(&target_feat),
        1,
        13,
        &mut reattack_out,
    );
    assert!(
        reattack_out.is_empty(),
        "must emit 0 candidates when articulation rows follow an existing GateOff"
    );

    // 5. push_coord_wave_cands keeps paired trailing GateOff row in lockstep for direct & 0xF7 rows.
    let mut wave_out = Vec::new();
    super::search_1v::push_coord_wave_cands(&target_g, &[0x21], 0, 1, &mut wave_out);
    assert_eq!(wave_out.len(), 1);
    assert_eq!(wave_out[0].1.wt_wave[0], 0x21);
    assert_eq!(wave_out[0].1.wt_wave[2], 0x20);
    assert_eq!(wave_out[0].1.wt_note[2], 0x80);

    // 5b. 0xF7 active wave + trailing direct GateOff: never un-gate GateOff; preserve 0xF5/0xF6/0x04.
    let mut f7_g = SidGenome {
        ad: 0x00,
        sr: 0xF6,
        firstwave: 0x09,
        pt_init: 0x0800,
        ..SidGenome::default()
    };
    set_wt_rows(
        &mut f7_g,
        &[(0xF5, 0x01), (0xF6, 0x44), (0xF7, 0x41), (0x04, 0x80), (0x40, 0x80)],
    );
    let mut f7_out = Vec::new();
    let f7_bi = super::search_1v::push_coord_wave_cands(&f7_g, &[0x21], 0, 1, &mut f7_out);
    assert_eq!(f7_bi, Some(2));
    assert_eq!(f7_out.len(), 1);
    let c = &f7_out[0].1;
    assert_eq!((c.wt_wave[0], c.wt_note[0]), (0xF5, 0x01));
    assert_eq!((c.wt_wave[1], c.wt_note[1]), (0xF6, 0x44));
    assert_eq!((c.wt_wave[2], c.wt_note[2]), (0xF7, 0x21));
    assert_eq!((c.wt_wave[3], c.wt_note[3]), (0x04, 0x80));
    assert_eq!((c.wt_wave[4], c.wt_note[4]), (0x20, 0x80));

    // 5c. Direct active wave + trailing 0xF7 GateOff stay in lockstep too.
    let mut f7_off_g = target_g;
    set_wt_rows(&mut f7_off_g, &[(0x41, 0x00), (0x04, 0x80), (0xF7, 0x40)]);
    let mut f7_off_out = Vec::new();
    let f7_off_bi = super::search_1v::push_coord_wave_cands(&f7_off_g, &[0x21], 0, 1, &mut f7_off_out);
    assert_eq!(f7_off_bi, Some(0));
    assert_eq!(f7_off_out.len(), 1);
    assert_eq!((f7_off_out[0].1.wt_wave[0], f7_off_out[0].1.wt_note[0]), (0x21, 0x00));
    assert_eq!((f7_off_out[0].1.wt_wave[2], f7_off_out[0].1.wt_note[2]), (0xF7, 0x20));

    // 5d. GateOff-only WT must never be overwritten with a gated-on wave.
    let mut only_off_g = target_g;
    set_wt_rows(&mut only_off_g, &[(0x40, 0x80)]);
    let mut only_off_out = Vec::new();
    let only_off_bi = super::search_1v::push_coord_wave_cands(&only_off_g, &[0x21], 0, 1, &mut only_off_out);
    assert_eq!(only_off_bi, None);
    assert!(only_off_out.is_empty());
}
