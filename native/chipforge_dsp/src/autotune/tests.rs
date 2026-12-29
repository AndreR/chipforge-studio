use super::*;

fn has_ringmod_or_sync(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let w = g.wt_wave[i];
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
    let mut target_g1 = SidGenome::default();
    target_g1.ad = 0x09;
    target_g1.sr = 0x98;
    set_wt_rows(&mut target_g1, &[(0x21, 0x00)]);

    let mut target_g2 = SidGenome::default();
    target_g2.ad = 0x04;
    target_g2.sr = 0x16;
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
    let mut opts = SearchOptions::default();
    opts.max_inner_threads = 1;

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
    let mut sust_g = SidGenome::default();
    sust_g.ad = 0x09;
    sust_g.sr = 0xC8;
    set_wt_rows(&mut sust_g, &[(0x21, 0x00)]);
    let mut trans_g = SidGenome::default();
    trans_g.ad = 0x02;
    trans_g.sr = 0x02; // S=0 short transient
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
    for lr in st_wav.chunks_exact(2) {
        l_sq += (lr[0] as f64) * (lr[0] as f64);
        r_sq += (lr[1] as f64) * (lr[1] as f64);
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

    let mut target_g = SidGenome::default();
    target_g.ad = 0x09;
    target_g.sr = 0x88;
    set_wt_rows(&mut target_g, &[(0x41, 0x00)]);
    let target_f = make_cross_filter(0x90, 0x60, 4);
    let sample = NoteSample {
        midi_pitch: 60,
        gate_sec: 0.25,
        velocity_dyn: 0.8,
    };
    let (ref_wav, _) = renderer.synthesize_genome_ex(
        &target_g,
        sample.midi_pitch,
        sample.gate_sec as f64,
        sample.velocity_dyn as f64,
        1,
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
        &[ref_feat.clone()],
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
        &[ref_feat.clone()],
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
        let mut g = SidGenome::default();
        g.ad = 0x09;
        g.sr = 0xA8;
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
        sample.midi_pitch,
        sample.gate_sec as f64,
        sample.velocity_dyn as f64,
        1,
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
        &[ref_feat.clone()],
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

    let mut g_dark = SidGenome::default();
    g_dark.ad = 0x09;
    g_dark.sr = 0xB8;
    set_wt_rows(&mut g_dark, &[(0x41, 0x00)]);
    let f_dark = make_cross_filter(0x90, 0x16, 2);

    let mut g_bright = SidGenome::default();
    g_bright.ad = 0x09;
    g_bright.sr = 0xB8;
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
    let mut g = SidGenome::default();
    g.ad = 0x09;
    g.sr = 0x98;
    set_wt_rows(&mut g, &[(0x41, 0x00)]);

    let r1 = FastGt2SidRenderer::new(22050, false, 1);
    for d in 1u8..=3u8 {
        let gd = crate::sid_model::with_silent_delay(&g, d);
        assert_eq!(gd.wt_wave[0], 0xE0, "leading silent step must be 0xE0");
        assert!(gd.wt_len <= 16);
        let vf = r1.build_voice_frames(&gd, 60, 0.30, 1.0, 1, true, None, 0.0);
        for f in 0..(d as usize) {
            assert_eq!(
                vf.frame_ctrl[f], 0x00,
                "delay={d}: frame {f} must be silent (ctrl=0x00), got {:#04x}",
                vf.frame_ctrl[f]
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
    let mut g_live = SidGenome::default();
    g_live.has_vib = 1;
    g_live.vibdelay = max_nf as u8;
    g_live.vib_cmp = 40;
    g_live.vib_shift = 2;
    canonicalize_dead_vibrato(&mut g_live, max_nf);
    assert_eq!(g_live.has_vib, 1);
    assert_eq!(g_live.vibdelay, max_nf as u8);

    // vibdelay > max_nf executes 0 times -> canonicalized to clean no-vibrato.
    let mut g_dead = g_live;
    g_dead.vibdelay = (max_nf + 1) as u8;
    canonicalize_dead_vibrato(&mut g_dead, max_nf);
    assert_eq!((g_dead.has_vib, g_dead.vibdelay, g_dead.vib_cmp, g_dead.vib_shift), (0, 0, 0, 0));

    // Leftover vibdelay without has_vib also clears cleanly when > max_nf.
    let mut g_leftover = SidGenome::default();
    g_leftover.has_vib = 0;
    g_leftover.vibdelay = (max_nf + 10) as u8;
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

    let mut clean = SidGenome::default();
    clean.ad = 0x18;
    clean.sr = 0x8A;
    clean.firstwave = 0x41;
    clean.wt_len = 1;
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
