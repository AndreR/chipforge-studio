use super::*;

#[test]
fn test_v22_trajectory_and_slope_matching() {
    let sr = 48000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    // Bidirectional arc: 0xF1 up -> delay -> 0xF2 down
    let g_arc = SidGenome {
        role_ch: 2,
        ad: 0x2A,
        sr: 0x0A,
        firstwave: 0x09,
        wt_len: 4,
        wt_wave: {
            let mut w = [0; 16];
            w[0] = 0x11;
            w[1] = 0xF1;
            w[2] = 0x0A;
            w[3] = 0xF2;
            w
        },
        wt_note: {
            let mut n = [0; 16];
            n[0] = 0xA8;
            n[1] = 0x90;
            n[2] = 0x80;
            n[3] = 0x78;
            n
        },
        ..Default::default()
    };

    // Opposite monotonic down slide
    let mut g_down = g_arc;
    g_down.wt_len = 2;
    g_down.wt_wave[1] = 0xF2;
    g_down.wt_note[1] = 0x50;

    let (w_arc, _) = renderer.synthesize_genome_with_len_ex(
        &g_arc, 79, 0.50, 1.0, 1, None, true, true, Some(0.75),
    );
    let (w_down, _) = renderer.synthesize_genome_with_len_ex(
        &g_down, 79, 0.50, 1.0, 1, None, true, true, Some(0.75),
    );
    let f_arc = compute_drum_audio_features(&w_arc, sr);
    let f_down = compute_drum_audio_features(&w_down, sr);

    assert!(f_arc.centroid_curve[0] > 0.0 && f_arc.centroid_curve[2] > 0.0);
    assert!(
        f_arc.f0_curve[2] > f_arc.f0_curve[0] + 0.20,
        "0xF1 arc must show rising f0_curve ({} -> {})",
        f_arc.f0_curve[0],
        f_arc.f0_curve[2]
    );
    assert!(
        f_arc.f0_curve[2] > f_arc.f0_curve[5] + 0.15,
        "0xF1->0xF2 arc must show falling tail ({} -> {})",
        f_arc.f0_curve[2],
        f_arc.f0_curve[5]
    );
    assert!(
        f_down.f0_curve[2] < f_down.f0_curve[0],
        "0xF2 down slide must show falling f0_curve"
    );
    let self_loss = compute_drum_patch_loss(&f_arc, &f_arc, Some(&g_arc));
    let cross_loss = compute_drum_patch_loss(&f_arc, &f_down, Some(&g_down));
    assert!(self_loss < 1e-5);
    assert!(cross_loss > 0.8, "trajectory slope mismatch should strongly separate arc vs down ({cross_loss})");

    // Broadband noise should leave f0_curve at 0.0
    let g_noise = SidGenome {
        ad: 0x08,
        sr: 0x08,
        firstwave: 0x09,
        wt_len: 1,
        wt_wave: {
            let mut w = [0; 16];
            w[0] = 0x81;
            w
        },
        wt_note: {
            let mut n = [0; 16];
            n[0] = 0xDF;
            n
        },
        ..Default::default()
    };
    let (w_noise, _) = renderer.synthesize_genome_with_len_ex(
        &g_noise, 46, 0.30, 1.0, 1, None, true, true, Some(0.50),
    );
    let f_noise = compute_drum_audio_features(&w_noise, sr);
    assert!(
        f_noise.f0_curve.iter().all(|&v| v == 0.0),
        "broadband noise should not populate tonal f0_curve"
    );
}

#[test]
fn test_v22_dynamic_filter_env_and_bidirectional_arc() {
    let grid = build_drum_filter_grid();
    assert!(grid.iter().any(|f| f.filt_env_ticks > 0 && f.filt_env_step < 0));
    assert!(grid.iter().any(|f| f.filt_env_ticks > 0 && f.filt_env_step > 0));

    let sr = 48000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let target_g = SidGenome {
        role_ch: 2,
        ad: 0x8A,
        sr: 0x0A,
        firstwave: 0x09,
        wt_len: 4,
        wt_wave: {
            let mut w = [0; 16];
            w[0] = 0x21;
            w[1] = 0xF1;
            w[2] = 0x06;
            w[3] = 0xF2;
            w
        },
        wt_note: {
            let mut n = [0; 16];
            n[0] = 0xAE;
            n[1] = 0x70;
            n[2] = 0x80;
            n[3] = 0x60;
            n
        },
        ..Default::default()
    };
    let target_f = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x70,
        filt_res: 6,
        filt_voice_mask: 0x07,
        filt_env_start: 0x1A,
        filt_env_ticks: 8,
        filt_env_step: 8,
        ..Default::default()
    };
    let (ref_wav, _) = renderer.synthesize_genome_with_len_ex(
        &target_g, 79, 0.45, 1.0, 1, Some(&target_f), true, true, Some(0.80),
    );
    let sample = NoteSample {
        midi_pitch: 79,
        gate_sec: 0.45,
        velocity_dyn: 1.0,
    };
    let bad_seed = SidGenome::default();
    let (best_g, best_f, init_l, best_l) =
        optimize_drum_patch_ex(&ref_wav, &sample, &bad_seed, 60, 777, sr, false, 1, true);
    assert!(
        best_l < init_l * 0.4,
        "v2.2 should strongly optimize bidirectional arc + env target (init={init_l}, best={best_l})"
    );
    assert!(
        (best_g.ad >> 4) >= 1 || best_f.filt_env_step > 0,
        "should discover soft attack or opening filter envelope for swelling arc (ad=0x{:02X}, step={})",
        best_g.ad,
        best_f.filt_env_step
    );
}

#[test]
fn test_v23_diff_spec_compass_steering_and_blue_island() {
    let sr = 48000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    // 1. 2-semitone dipole detection: ref at 0xBC vs cand at 0xBA
    let g_ref = SidGenome {
        role_ch: 2,
        ad: 0x0A,
        sr: 0x08,
        firstwave: 0x09,
        wt_len: 1,
        wt_wave: {
            let mut w = [0; 16];
            w[0] = 0x11;
            w
        },
        wt_note: {
            let mut n = [0; 16];
            n[0] = 0xBC;
            n
        },
        ..Default::default()
    };

    let mut g_lo = g_ref;
    g_lo.wt_note[0] = 0xBA;

    let (w_ref, _) = renderer.synthesize_genome_with_len_ex(
        &g_ref, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
    );
    let (w_lo, _) = renderer.synthesize_genome_with_len_ex(
        &g_lo, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
    );
    let f_ref = compute_drum_audio_features(&w_ref, sr);
    let f_lo = compute_drum_audio_features(&w_lo, sr);
    let loss_dipole = compute_drum_patch_loss(&f_ref, &f_lo, Some(&g_lo));
    assert!(loss_dipole > 0.2, "48-bin fine spec must expose 2-semitone dipole ({loss_dipole})");

    let comp_dip = compute_drum_diff_compass(&w_ref, &w_lo, sr);
    assert!(
        (comp_dip.pitch_shift_st - 2.0).abs() < 0.7,
        "compass must detect +2 st shift, got {}",
        comp_dip.pitch_shift_st
    );

    // 2. Pitch slope polarity error: ref glides up (0xF1) vs cand glides down (0xF2)
    let mut g_up = g_ref;
    g_up.wt_len = 2;
    g_up.wt_wave[0] = 0x11;
    g_up.wt_note[0] = 0xB2;
    g_up.wt_wave[1] = 0xF1;
    g_up.wt_note[1] = 0x70;
    let mut g_dn = g_up;
    g_dn.wt_wave[1] = 0xF2;
    let (w_up, _) = renderer.synthesize_genome_with_len_ex(
        &g_up, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
    );
    let (w_dn, _) = renderer.synthesize_genome_with_len_ex(
        &g_dn, 69, 0.35, 1.0, 1, None, true, true, Some(0.50),
    );
    let comp_slp = compute_drum_diff_compass(&w_up, &w_dn, sr);
    assert!(
        comp_slp.pitch_slope_err_st > 1.5,
        "compass must detect opposing slope polarity ({})",
        comp_slp.pitch_slope_err_st
    );

    // 3. Blue island localization: synthetic ref = 180 Hz + mid/late 2200 Hz partial vs 180 Hz only
    let n = (0.50 * sr as f64) as usize;
    let mut s_ref = vec![0.0f32; n];
    let mut s_cand = vec![0.0f32; n];
    for i in 0..n {
        let t = (i as f32) / (sr as f32);
        let env_lo = (-t * 7.0).exp();
        let lo = (2.0 * PI * 180.0 * t).sin() * env_lo;
        let env_hi = ((t - 0.12).max(0.0) * 18.0).min(1.0) * (-(t - 0.12).max(0.0) * 6.0).exp();
        let hi = 0.65 * (2.0 * PI * 2200.0 * t).sin() * env_hi;
        s_cand[i] = lo;
        s_ref[i] = lo + hi;
    }
    let comp_bi = compute_drum_diff_compass(&s_ref, &s_cand, sr);
    assert!(
        comp_bi.blue_island.deficit_db > 10.0,
        "must detect strong blue island deficit ({})",
        comp_bi.blue_island.deficit_db
    );
    assert!(
        (comp_bi.blue_island.f_hz / 2200.0).log2().abs() < 0.25,
        "blue island freq should localize near 2200 Hz, got {} Hz",
        comp_bi.blue_island.f_hz
    );
    assert!(
        comp_bi.blue_island.t_start_frac >= 0.12,
        "late partial blue island should report t_start_frac >= 0.12, got {}",
        comp_bi.blue_island.t_start_frac
    );

    // 4. Mid/High crest factor distinguishes broadband noise vs discrete RingMod spikes
    let g_noise = SidGenome {
        ad: 0x06,
        sr: 0x05,
        wt_len: 1,
        wt_wave: {
            let mut w = [0; 16];
            w[0] = 0x81;
            w
        },
        wt_note: {
            let mut n = [0; 16];
            n[0] = 0xDF;
            n
        },
        ..Default::default()
    };
    let mut g_rm = g_noise;
    g_rm.wt_wave[0] = 0x15;
    g_rm.wt_note[0] = 0xB1;
    g_rm.ring_mod_ratio = 1.498;
    let (w_noise, _) = renderer.synthesize_genome_with_len_ex(
        &g_noise, 38, 0.25, 1.0, 1, None, true, true, Some(0.50),
    );
    let (w_rm, _) = renderer.synthesize_genome_with_len_ex(
        &g_rm, 38, 0.25, 1.0, 1, None, true, true, Some(0.50),
    );
    let fn_noise = compute_drum_audio_features(&w_noise, sr);
    let fn_rm = compute_drum_audio_features(&w_rm, sr);
    assert!(
        fn_rm.crest_body > fn_noise.crest_body + 0.30,
        "RingMod must show higher mid/high crest factor than broadband noise (rm={} vs noise={})",
        fn_rm.crest_body,
        fn_noise.crest_body
    );
}

#[test]
fn test_drum_gpu_vs_cpu_snare_parity() {
    let Some(cuda) = crate::cuda_backend::require_cuda_engine_or_skip("test_drum_gpu_vs_cpu_snare_parity") else {
        return;
    };
    assert!(cuda.has_drum_loss_gpu(), "PTX must expose the drum loss GPU kernel");
    let sr = 48000u32;
    let n_target = 15360usize; // 0.32 s @ 48 kHz
    let eff_pitch = 60i32;
    let gate_long = 0.14f64;
    let gate_short = 0.08f64;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    // Broadband acoustic-snare-like reference (tonal thump + sustained filtered noise, ref_flat_b >= 0.25)
    let mut ref_wav = vec![0.0f32; n_target];
    let mut rng = 0x1234_5678_9ABC_DEF0u64;
    for (i, out) in ref_wav.iter_mut().enumerate() {
        let t = i as f32 / sr as f32;
        rng = rng.wrapping_mul(6364136223846793005).wrapping_add(1);
        let n_white = (((rng >> 33) as i32) as f32) / (i32::MAX as f32);
        let env_n = (-t * 14.0).exp();
        let env_t = (-t * 28.0).exp();
        let f_body = 190.0 + 140.0 * (-t * 60.0).exp();
        let tone = (2.0 * PI * f_body * t).sin() * env_t * 0.45;
        *out = tone + n_white * env_n * 0.70;
    }
    let ref_feat = compute_drum_audio_features(&ref_wav, sr);
    assert!(
        ref_feat.flatness_body >= 0.25,
        "expected broadband snare ref, got flatness_body={}",
        ref_feat.flatness_body
    );

    let (gt_hr, _) = compute_physical_gatetimers(1);
    // Diverse 16 snare/noise candidates (has_test_f0 true/false, pure 0x81, 0x81->0x11, 0x81->0x41->0x81, loop, 0xF5/0xF6, S>0 dual-gate)
    let cands = vec![
        make_drum_genome(&[(0x81, 0xD2)], 0x0500, -1, 0x06, 0x06, 0, 1.498, eff_pitch, 1), // has_test_f0=false first
        make_drum_genome(&[(0x81, 0xD0), (0x41, 0xA6), (0x81, 0xCA)], 0x0580, -1, 0x07, 0x26, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD4), (0x41, 0xAC), (0x81, 0xCE), (0x11, 0xA4), (0x81, 0xC8)], 0x0540, -1, 0x04, 0x04, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD2), (0x11, 0xA8), (0x81, 0xD0), (0x11, 0xA2), (0x81, 0xCA), (0x81, 0xC4)], 0x0500, 4, 0x08, 0x27, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD4), (0x21, 0xA6), (0x81, 0xD0), (0x11, 0x9E), (0x81, 0xCC)], 0x0500, -1, 0x09, 0x19, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD8), (0x41, 0xAE), (0x81, 0xD4)], 0x0380, -1, 0x06, 0x05, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xDF), (0x81, 0xDC)], 0x0400, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD8), (2, 0x80), (0xF6, 0x24)], 0x0400, -1, 0x03, 0xC4, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD2), (1, 0x80), (0x80, 0xD2)], 0x0400, -1, 0x03, 0xC4, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD4), (0x11, 0xA4)], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, 1), // tonal tail penalty cand
        make_drum_genome(&[(0x41, 0xA6), (0x81, 0xCF)], 0x0200, -1, 0x07, 0x07, 0, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xCF), (0x11, 0xAA), (0x81, 0xD5)], 0x0400, -1, 0x06, 0x08, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD6)], 0x0400, -1, 0x05, 0x05, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xC8), (0x81, 0xCE), (0x81, 0xD3)], 0x0400, -1, 0x07, 0x46, gt_hr, 1.498, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xD0), (0x15, 0xB8), (0x81, 0xCA)], 0x0500, -1, 0x08, 0x08, gt_hr, 1.414, eff_pitch, 1),
        make_drum_genome(&[(0x81, 0xCE), (0x51, 0xAA), (0x81, 0xD6)], 0x0500, -1, 0x0A, 0x0A, gt_hr, 1.498, eff_pitch, 1),
    ];
    assert_eq!(cands.len(), 16);

    let filters: [Option<FilterSpec>; 3] = [
        None,
        Some(FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x20, // BP
            filt_voice_mask: 0x07,
            filt_cutoff: 0x60,
            filt_res: 6,
            ..FilterSpec::default()
        }),
        Some(FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x40, // HP
            filt_voice_mask: 0x07,
            filt_cutoff: 0x48,
            filt_res: 4,
            ..FilterSpec::default()
        }),
    ];

    let mut max_diff = 0.0f32;
    for (fi, filt) in filters.iter().enumerate() {
        let gpu_losses = eval_drum_cands(
            &cands,
            filt.as_ref(),
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            &ref_feat,
            &renderer,
            true,
        );
        for (ci, g) in cands.iter().enumerate() {
            let cpu_l = eval_drum_dual_gate(
                g,
                filt.as_ref(),
                eff_pitch,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
            );
            let diff = (gpu_losses[ci] - cpu_l).abs();
            eprintln!(
                "snare parity f={fi} c={ci:02}: cpu={cpu_l:.6}, gpu={:.6}, diff={diff:.6}",
                gpu_losses[ci]
            );
            if diff > max_diff {
                max_diff = diff;
            }
        }
    }
    eprintln!("test_drum_gpu_vs_cpu_snare_parity MAX_DIFF (16x3) = {max_diff:.6}");
    assert!(
        max_diff < 2e-2,
        "Snare GPU vs CPU loss mismatch exceeded 2e-2: max_diff={max_diff:.6}"
    );

    // Also check FULL Stage-1 probe genome set (0xF1/0xF2/0xF5/0xF6/Noise + explicit RM/Sync parity cases)
    let mut stage1_probe = build_drum_candidate_genomes_no_mod(eff_pitch, 1);
    let probe_start = stage1_probe.len();
    let (gt_hr_test, _) = compute_physical_gatetimers(1);
    const RM_WAVES: [u8; 9] = [0x15, 0x55, 0x13, 0x53, 0x17, 0x57, 0x35, 0x65, 0x75];
    const RM_PROBE_NOTES: [u8; 4] = [0xB4, 0xC0, 0xCE, 0xDC];
    const RM_PROBE_RATIOS: [f32; 8] = [0.55, 0.707, 1.26, 1.414, 1.85, 2.24, 3.45, 5.12];
    for &w in &RM_WAVES {
        for &note_b in &RM_PROBE_NOTES {
            for &ratio in &RM_PROBE_RATIOS {
                stage1_probe.push(make_drum_genome(
                    &[(w, note_b)],
                    0x0500, -1, 0x08, 0x08, gt_hr_test, ratio, eff_pitch, 1,
                ));
            }
        }
    }
    let probe_gpu = eval_drum_cands(
        &stage1_probe,
        None,
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        true,
    );
    let probe_cpu: Vec<f32> = stage1_probe
        .par_iter()
        .map(|g| {
            eval_drum_dual_gate(
                g,
                None,
                eff_pitch,
                gate_long,
                gate_short,
                n_target,
                &ref_feat,
                &renderer,
            )
        })
        .collect();
    let mut arch_max_diff = 0.0f32;
    let mut arch_worst = 0usize;
    let mut probe_max_diff = 0.0f32;
    let mut worst_idx = 0usize;
    let mut big_diffs = Vec::new();
    for (i, (&gl, &cl)) in probe_gpu.iter().zip(probe_cpu.iter()).enumerate() {
        let d = (gl - cl).abs();
        if i < probe_start && d > arch_max_diff {
            arch_max_diff = d;
            arch_worst = i;
        }
        if d > probe_max_diff {
            probe_max_diff = d;
            worst_idx = i;
        }
        if d > 1e-2 {
            big_diffs.push((d, i, cl, gl));
        }
    }
    big_diffs.sort_by(|a, b| b.0.total_cmp(&a.0));
    eprintln!(
        "Stage1 arch (0..{probe_start}) MAX_DIFF = {arch_max_diff:.6} (idx={arch_worst}); total {} diffs > 1e-2:",
        big_diffs.len()
    );
    for &(d, idx, cl, gl) in big_diffs.iter().take(10) {
        let g = &stage1_probe[idx];
        eprintln!(
            "  idx={idx:03} diff={d:.6} cpu={cl:.6} gpu={gl:.6} wt={:02X?} note={:02X?} ad={:02X} sr={:02X} rm={:.4}",
            &g.wt_wave[..g.wt_len.min(4) as usize],
            &g.wt_note[..g.wt_len.min(4) as usize],
            g.ad,
            g.sr,
            g.ring_mod_ratio
        );
    }
    // Check whether worst_idx diff is from CUDA synthesis or GPU drum loss kernel
    if let Some(cuda) = crate::cuda_backend::global_cuda_engine() {
        let g = &stage1_probe[worst_idx];
        let target_sec = n_target as f64 / (renderer.sr as f64);
        let vf = renderer.build_voice_frames_ex(
            g, eff_pitch, gate_long, 1.0, 1, true, Some(target_sec + 0.025), None, 0.0,
        );
        let nf = vf.n_frames;
        let job = crate::cuda_backend::GpuNoteJob {
            frame_ctrl: vf.frame_ctrl,
            frame_freq: vf.frame_freq,
            frame_pw: vf.frame_pw,
            frame_ad: vf.frame_ad,
            frame_sr: vf.frame_sr,
            frame_cut: vec![0xFF; nf],
            frame_res: vec![0; nf],
            frame_fmode: vec![0x90; nf],
            voice_is_filtered: false,
            trim_test_f0: vf.has_test_f0,
            ring_mod_ratio: g.ring_mod_ratio,
            mod_ratio_end: g.mod_ratio_end,
            mod_sweep_ticks: g.mod_sweep_ticks,
        };
        let n_eval = (n_target + renderer.samples_per_frame).min(nf * renderer.samples_per_frame);
        let cfg = crate::cuda_backend::FusedBatchConfig {
            sample_rate: renderer.sr,
            is_6581: renderer.is_6581,
            aa_decimation: true,
            n_frames: nf,
            samples_per_frame: renderer.samples_per_frame,
            n_out_samples: n_eval,
            peak_norm: true,
        };
        if let Ok((wavs, _, _)) = cuda.render_fused_batch(&[job], cfg) {
            let mut w_gpu = wavs[0].clone();
            w_gpu.truncate(n_target);
            let gwav_cpu_loss = compute_drum_patch_loss(
                &ref_feat,
                &compute_drum_audio_features(&w_gpu, renderer.sr),
                Some(g),
            );
            let (mut w_cpu, _) = renderer.synthesize_genome_with_len_ex(
                g, eff_pitch, gate_long, 1.0, 1, None, true, true, Some(target_sec + 0.025),
            );
            w_cpu.truncate(n_target);
            let max_wav_err = w_cpu.iter().zip(w_gpu.iter()).map(|(a, b)| (a - b).abs()).fold(0.0f32, f32::max);
            eprintln!(
                "  worst_idx={worst_idx} diag (probe_max_diff={probe_max_diff:.6}): cpu_loss={:.6}, gpu_wav_cpu_loss={gwav_cpu_loss:.6}, gpu_loss={:.6}, max_wav_err={max_wav_err:.6}",
                probe_cpu[worst_idx],
                probe_gpu[worst_idx]
            );
            assert!(
                (gwav_cpu_loss - probe_gpu[worst_idx]).abs() < 1e-3,
                "GPU drum loss kernel mismatch on worst_idx={worst_idx}"
            );
        }
    }
    assert!(
        arch_max_diff < 2e-2,
        "Stage1 arch GPU vs CPU mismatch exceeded 2e-2: {arch_max_diff:.6}"
    );
    let probe_rel_diff = probe_max_diff / probe_cpu[worst_idx].abs().max(1.0);
    assert!(
        probe_max_diff < 0.35 && probe_rel_diff < 0.02 && big_diffs.len() <= 4,
        "Stage1 RM/Sync probe GPU vs CPU mismatch too large: probe_max_diff={probe_max_diff:.6} (rel={probe_rel_diff:.4}), big_diffs={}",
        big_diffs.len()
    );

    // Check Multi-Dry Filter Grid (`screen_filter_grid_for_bases`: 4 bases x 16 filters = 64 GPU jobs)
    let fg_bases = cands[..4].to_vec();
    let fg_specs: Vec<FilterSpec> = (0..16)
        .map(|k| FilterSpec {
            filt_enabled: if k == 0 { 0 } else { 1 },
            filt_mode: [0x90, 0xA0, 0xC0, 0xD0][k % 4],
            filt_cutoff: (0x20 + k * 12) as u8,
            filt_res: ((k * 3) % 15) as u8,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        })
        .collect();
    let (fg_best_l, fg_best_g, fg_best_f) = screen_filter_grid_for_bases(
        &fg_bases,
        &fg_specs,
        f32::INFINITY,
        fg_bases[0],
        fg_specs[0],
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
        true,
    );
    let mut cpu_best_fg_l = f32::INFINITY;
    for bg in &fg_bases {
        for fs in &fg_specs {
            let fo = active_filter_opt(fs);
            let l = eval_drum_dual_gate(
                bg, fo, eff_pitch, gate_long, gate_short, n_target, &ref_feat, &renderer,
            );
            if l < cpu_best_fg_l {
                cpu_best_fg_l = l;
            }
        }
    }
    let fg_verify_cpu = eval_drum_dual_gate(
        &fg_best_g,
        active_filter_opt(&fg_best_f),
        eff_pitch,
        gate_long,
        gate_short,
        n_target,
        &ref_feat,
        &renderer,
    );
    let fg_diff = (fg_best_l - fg_verify_cpu).abs();
    let fg_winner_diff = (fg_best_l - cpu_best_fg_l).abs();
    eprintln!(
        "Multi-Dry FG (4x16=64) GPU vs CPU: gpu_best={fg_best_l:.6}, cpu_verify={fg_verify_cpu:.6}, cpu_best={cpu_best_fg_l:.6}, diff={fg_diff:.6}, winner_diff={fg_winner_diff:.6}"
    );
    assert!(
        fg_diff < 2e-2 && fg_winner_diff < 2e-2,
        "Multi-Dry FG GPU vs CPU mismatch: fg_diff={fg_diff:.6}, winner_diff={fg_winner_diff:.6}"
    );
}

#[test]
fn test_stage6_drum_fine_mod_ring_and_wt_loop_tonal_noise_parity() {
    let sr = 48000u32;
    let n_target = 19200usize; // 0.40 s @ 48 kHz
    let target_sec = n_target as f64 / (sr as f64);
    let eff_pitch = 60i32;
    let gate_long = 0.25f64;
    let gate_short = 0.25f64;
    let renderer = FastGt2SidRenderer::new(sr, false, 4); // 4x PAL 8580
    let (gt_hr, _) = compute_physical_gatetimers(4);

    // 1. Smooth filtered-noise cymbal reference (non-looping 0x81 noise + HP filter)
    let g_smooth = make_drum_genome(
        &[(0x81, 0xDF)],
        0x0400,
        -1,
        0x09,
        0x09,
        gt_hr,
        1.498,
        eff_pitch,
        4,
    );
    let hp_filt = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x40, // HP
        filt_voice_mask: 0x07,
        filt_cutoff: 0x68,
        filt_res: 2,
        ..FilterSpec::default()
    };
    let (mut w_smooth, _) = renderer.synthesize_genome_with_len_ex(
        &g_smooth,
        eff_pitch,
        gate_long,
        1.0,
        1,
        Some(&hp_filt),
        true,
        true,
        Some(target_sec + 0.025),
    );
    w_smooth.truncate(n_target);
    let f_smooth = compute_drum_audio_features(&w_smooth, sr);
    assert!(
        f_smooth.flatness_body >= 0.20,
        "expected broadband noise cymbal ref, got flatness_body={}",
        f_smooth.flatness_body
    );

    // 2. PERC 51-style tonal<->noise WT loop: [51:D7 21:DC 81:DF], wt_loop=0
    let g_perc51 = make_drum_genome(
        &[(0x51, 0xD7), (0x21, 0xDC), (0x81, 0xDF)],
        0x0400,
        0,
        0x09,
        0x09,
        gt_hr,
        1.498,
        eff_pitch,
        4,
    );
    let (mut w_perc51, _) = renderer.synthesize_genome_with_len_ex(
        &g_perc51,
        eff_pitch,
        gate_long,
        1.0,
        1,
        None,
        true,
        true,
        Some(target_sec + 0.025),
    );
    w_perc51.truncate(n_target);
    let f_perc51 = compute_drum_audio_features(&w_perc51, sr);

    // 3. PERC 53-style F2 portamento-noise WT loop: [81:98 F2:FF 01:80], wt_loop=0 (plus raw [81:CF F2:15 01:80] in parity batch)
    let g_perc53 = make_drum_genome(
        &[(0x81, 0x98), (0xF2, 0xFF), (0x01, 0x80)],
        0x0400,
        0,
        0x09,
        0x09,
        gt_hr,
        1.498,
        eff_pitch,
        4,
    );
    let (mut w_perc53, _) = renderer.synthesize_genome_with_len_ex(
        &g_perc53,
        eff_pitch,
        gate_long,
        1.0,
        1,
        Some(&hp_filt),
        true,
        true,
        Some(target_sec + 0.025),
    );
    w_perc53.truncate(n_target);
    let f_perc53 = compute_drum_audio_features(&w_perc53, sr);

    assert!(
        f_perc51.fine_mod_ring > f_smooth.fine_mod_ring + 0.08,
        "PERC 51 tonal<->noise loop must yield higher fine_mod_ring than smooth noise (perc51={}, smooth={})",
        f_perc51.fine_mod_ring,
        f_smooth.fine_mod_ring
    );
    assert!(
        f_perc53.fine_mod_ring > f_smooth.fine_mod_ring + 0.04,
        "PERC 53 F2 portamento-noise loop must yield higher fine_mod_ring than smooth noise (perc53={}, smooth={})",
        f_perc53.fine_mod_ring,
        f_smooth.fine_mod_ring
    );

    // Verify wt_loop >= 0 tonal_noise_pen fix & preserved wt_loop < 0 behavior
    let g_nonloop_noise_tail = make_drum_genome(
        &[(0x51, 0xD7), (0x81, 0xDF)],
        0x0400,
        -1,
        0x09,
        0x09,
        gt_hr,
        1.498,
        eff_pitch,
        4,
    );
    let g_pure_tonal_loop = make_drum_genome(
        &[(0x51, 0xD7), (0x21, 0xDC)],
        0x0400,
        0,
        0x09,
        0x09,
        gt_hr,
        1.498,
        eff_pitch,
        4,
    );
    let pen_nonloop = compute_drum_tonal_noise_pen(f_smooth.flatness_body, &g_nonloop_noise_tail);
    let pen_perc51 = compute_drum_tonal_noise_pen(f_smooth.flatness_body, &g_perc51);
    let pen_pure_loop = compute_drum_tonal_noise_pen(f_smooth.flatness_body, &g_pure_tonal_loop);
    assert!(pen_nonloop == 0.0, "non-looping WT ending in 0x81 must stay unpenalized, got {pen_nonloop}");
    assert!(
        (pen_perc51 - 1.60 * (2.0 / 3.0)).abs() < 1e-5,
        "PERC 51 2/3 tonal loop must get scaled tonal_noise_pen, got {pen_perc51}"
    );
    assert!(
        (pen_pure_loop - 2.60).abs() < 1e-5,
        "pure tonal loop must keep full 2.60 tonal_noise_pen, got {pen_pure_loop}"
    );

    let loss_self = compute_drum_patch_loss(&f_smooth, &f_smooth, Some(&g_smooth));
    let loss_perc51 = compute_drum_patch_loss(&f_smooth, &f_perc51, Some(&g_perc51));
    let loss_perc53 = compute_drum_patch_loss(&f_smooth, &f_perc53, Some(&g_perc53));
    assert!(loss_self < 1e-5);
    assert!(
        loss_perc51 > 1.5,
        "PERC 51 must be strongly penalized (fine_mod_ring + wt_loop tonal_noise_pen), got {loss_perc51}"
    );
    assert!(
        loss_perc53 > 0.3,
        "PERC 53 F2 portamento-noise loop must be penalized, got {loss_perc53}"
    );

    // 4. CUDA CPU/GPU 1:1 parity on eval_drum_cands (>= 16 cands)
    if let Some(cuda) = crate::cuda_backend::require_cuda_engine_or_skip("test_stage6_drum_fine_mod_ring_and_wt_loop_tonal_noise_parity") {
        assert!(cuda.has_drum_loss_gpu(), "PTX must expose the drum loss GPU kernel");
        let g_perc53_raw = make_drum_genome(
                &[(0x81, 0xCF), (0xF2, 0x15), (0x01, 0x80)],
                0x0400,
                0,
                0x09,
                0x09,
                gt_hr,
                1.498,
                eff_pitch,
                4,
            );
            let mut parity_cands = vec![g_smooth, g_perc51, g_perc53, g_perc53_raw];
            for k in 0..12u8 {
                let g_pad = match k % 3 {
                    0 => make_drum_genome(
                        &[(0x41, 0xCC), (0x81, 0xD8 + (k & 3))],
                        0x0400,
                        0,
                        0x09,
                        0x09,
                        gt_hr,
                        1.498,
                        eff_pitch,
                        4,
                    ),
                    1 => make_drum_genome(
                        &[(0x81, 0x96 + k), (0xF2, 0xE0 + (k & 15)), (0x01, 0x80)],
                        0x0400,
                        0,
                        0x09,
                        0x09,
                        gt_hr,
                        1.498,
                        eff_pitch,
                        4,
                    ),
                    _ => make_drum_genome(
                        &[(0x81, 0xD4 + (k & 3)), (0x81, 0xCE)],
                        0x0400,
                        -1,
                        0x09,
                        0x09,
                        gt_hr,
                        1.498,
                        eff_pitch,
                        4,
                    ),
                };
                parity_cands.push(g_pad);
            }
            let gpu_losses = eval_drum_cands(
                &parity_cands,
                None,
                eff_pitch,
                gate_long,
                gate_short,
                n_target,
                &f_smooth,
                &renderer,
                true,
            );
            let jobs: Vec<crate::cuda_backend::GpuNoteJob> = parity_cands
                .iter()
                .map(|g| {
                    let vf = renderer.build_voice_frames_ex(
                        g,
                        eff_pitch,
                        gate_long,
                        1.0,
                        1,
                        true,
                        Some(target_sec + 0.025),
                        None,
                        0.0,
                    );
                    let nf = vf.n_frames;
                    crate::cuda_backend::GpuNoteJob {
                        frame_ctrl: vf.frame_ctrl,
                        frame_freq: vf.frame_freq,
                        frame_pw: vf.frame_pw,
                        frame_ad: vf.frame_ad,
                        frame_sr: vf.frame_sr,
                        frame_cut: vec![0xFF; nf],
                        frame_res: vec![0; nf],
                        frame_fmode: vec![0x90; nf],
                        voice_is_filtered: false,
                        trim_test_f0: vf.has_test_f0,
                        ring_mod_ratio: g.ring_mod_ratio,
                        mod_ratio_end: g.mod_ratio_end,
                        mod_sweep_ticks: g.mod_sweep_ticks,
                    }
                })
                .collect();
            let nf_max = jobs.iter().map(|j| j.frame_ctrl.len()).max().unwrap_or(1);
            let n_out = nf_max * renderer.samples_per_frame;
            let n_eval = (n_target + renderer.samples_per_frame).min(n_out);
            let cfg = crate::cuda_backend::FusedBatchConfig {
                sample_rate: renderer.sr,
                is_6581: renderer.is_6581,
                aa_decimation: true,
                n_frames: nf_max,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples: n_eval,
                peak_norm: true,
            };
            let (gpu_wavs, _, _) = cuda
                .render_fused_batch(&jobs, cfg)
                .expect("render_fused_batch failed");
            let mut max_loss_diff = 0.0f32;
            let mut max_e2e_diff = 0.0f32;
            for (ci, g) in parity_cands.iter().enumerate() {
                let mut w_gpu = gpu_wavs[ci].clone();
                w_gpu.truncate(n_target);
                let gwav_cpu_loss = compute_drum_patch_loss(
                    &f_smooth,
                    &compute_drum_audio_features(&w_gpu, sr),
                    Some(g),
                );
                let loss_diff = (gpu_losses[ci] - gwav_cpu_loss).abs();
                if loss_diff > max_loss_diff {
                    max_loss_diff = loss_diff;
                }
                let cpu_e2e = eval_drum_dual_gate(
                    g,
                    None,
                    eff_pitch,
                    gate_long,
                    gate_short,
                    n_target,
                    &f_smooth,
                    &renderer,
                );
                let e2e_diff = (gpu_losses[ci] - cpu_e2e).abs();
                if e2e_diff > max_e2e_diff {
                    max_e2e_diff = e2e_diff;
                }
            }
            assert!(
                max_loss_diff < 1e-3,
                "Stage 6.3 CPU/GPU drum loss parity mismatch: max_loss_diff={max_loss_diff:.6}"
            );
            assert!(
                max_e2e_diff < 2e-2,
                "Stage 6.3 CPU/GPU e2e eval_drum_cands parity mismatch: max_e2e_diff={max_e2e_diff:.6}"
            );
    }
}

#[test]
fn test_drum_peak_deficit_preserves_self_loss_and_penalizes_attenuation() {
    let sr = 48000u32;
    let n = (0.18 * sr as f32) as usize;
    let make_wav = |amp: f32| -> Vec<f32> {
        (0..n)
            .map(|i| {
                let t = i as f32 / sr as f32;
                amp * (-t * 24.0).exp() * (2.0 * std::f32::consts::PI * 140.0 * t).sin()
            })
            .collect()
    };

    let f_quiet = compute_drum_audio_features(&make_wav(0.08), sr);
    let self_quiet = compute_drum_patch_loss(&f_quiet, &f_quiet, None);
    assert!(self_quiet < 1e-5, "quiet drum self_loss must stay 0, got {self_quiet}");

    let f_loud = compute_drum_audio_features(&make_wav(0.80), sr);
    let self_loud = compute_drum_patch_loss(&f_loud, &f_loud, None);
    assert!(self_loud < 1e-5, "loud drum self_loss must stay 0, got {self_loud}");

    let loss_att = compute_drum_patch_loss(&f_loud, &f_quiet, None);
    let expected = 0.5 * (0.25f32 / f_quiet.peak).ln().powi(2);
    assert!(
        (loss_att - expected).abs() < 1e-3,
        "attenuated drum peak_deficit mismatch: loss={loss_att:.6}, expected={expected:.6}, q_peak={:.6}",
        f_quiet.peak
    );

    // Sub-0.25 reference clamps peak_floor to ref_feat.peak (not 0.25).
    let f_mid_q = compute_drum_audio_features(&make_wav(0.15), sr);
    let f_tiny = compute_drum_audio_features(&make_wav(0.05), sr);
    let loss_sub = compute_drum_patch_loss(&f_mid_q, &f_tiny, None);
    let expected_sub = 0.5 * (f_mid_q.peak / f_tiny.peak).ln().powi(2);
    assert!(
        (loss_sub - expected_sub).abs() < 1e-3,
        "sub-0.25 ref peak_deficit mismatch: loss={loss_sub:.6}, expected={expected_sub:.6}"
    );

    // Silence must stay strictly worse than a 1e-4 attenuated hit (no inverted sentinel).
    let f_near_sil = compute_drum_audio_features(&make_wav(1.5e-4), sr);
    let f_sil = compute_drum_audio_features(&vec![0.0f32; n], sr);
    let loss_near_sil = compute_drum_patch_loss(&f_loud, &f_near_sil, None);
    let loss_sil = compute_drum_patch_loss(&f_loud, &f_sil, None);
    assert!(
        loss_sil > loss_near_sil,
        "silence ({loss_sil:.3}) must be worse than near-silent hit ({loss_near_sil:.3})"
    );
    assert_eq!(compute_drum_patch_loss(&f_sil, &f_sil, None), 0.0);
}

#[test]
fn test_drum_gpu_peak_deficit_quiet_and_silent_ref_parity() {
    let Some(cuda) = crate::cuda_backend::require_cuda_engine_or_skip("test_drum_gpu_peak_deficit_quiet_and_silent_ref_parity") else {
        return;
    };
    assert!(cuda.has_drum_loss_gpu(), "PTX must expose the drum loss GPU kernel");
    let sr = 48000u32;
    let n_target = 15360usize;
    let eff_pitch = 60i32;
    let gate_long = 0.14f64;
    let gate_short = 0.08f64;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    // Quiet reference (peak < 0.25) and completely silent reference (peak == 0.0).
    let quiet_wav: Vec<f32> = (0..n_target)
        .map(|i| {
            let t = i as f32 / sr as f32;
            0.09 * (-t * 20.0).exp() * (2.0 * PI * 180.0 * t).sin()
        })
        .collect();
    let silent_wav = vec![0.0f32; n_target];
    let mut cands = Vec::with_capacity(16);
    // Diverse 16 candidates so eval_drum_cands ALWAYS hits CUDA (>= 16), including:
    // - [0] silent candidate (control=0x08 test-bit reset, peak == 0.0 -> tests GPU 0.0 / 100.0 sentinel)
    // - [1] slow-attack attenuated candidate (bypass sanitize_drum_genome's A<=8 clamp so A=0xE=5s
    //       keeps peak strictly inside [1e-4, rf.peak) over the 0.14s gate -> tests peak_def > 0)
    // - [2..15] normal loud drum variants
    cands.push(make_drum_genome(&[(0x08, 0xA0)], 0x0300, -1, 0x00, 0x00, 0, 1.498, eff_pitch, 1));
    let mut slow_att = make_drum_genome(&[(0x11, 0xA4)], 0x0400, -1, 0x84, 0x00, 0, 1.498, eff_pitch, 1);
    slow_att.ad = 0xE4;
    cands.push(slow_att);
    cands.push(make_drum_genome(&[(0x81, 0xD2)], 0x0500, -1, 0x06, 0x06, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x41, 0xA6), (0x81, 0xCF)], 0x0200, -1, 0x07, 0x07, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x11, 0x90)], 0x0300, -1, 0x0F, 0x00, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xD0), (0x41, 0xA6), (0x81, 0xCA)], 0x0580, -1, 0x07, 0x26, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xD4), (0x41, 0xAC), (0x81, 0xCE)], 0x0540, -1, 0x04, 0x04, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xD2), (0x11, 0xA8), (0x81, 0xD0)], 0x0500, -1, 0x08, 0x27, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xD4), (0x21, 0xA6), (0x81, 0xD0)], 0x0500, -1, 0x09, 0x19, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xD8), (0x41, 0xAE), (0x81, 0xD4)], 0x0380, -1, 0x06, 0x05, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xDF), (0x81, 0xDC)], 0x0400, -1, 0x07, 0x07, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xD4), (0x11, 0xA4)], 0x0400, -1, 0x06, 0x06, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xCF), (0x11, 0xAA), (0x81, 0xD5)], 0x0400, -1, 0x06, 0x08, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xD6)], 0x0400, -1, 0x05, 0x05, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xC8), (0x81, 0xCE), (0x81, 0xD3)], 0x0400, -1, 0x07, 0x46, 0, 1.498, eff_pitch, 1));
    cands.push(make_drum_genome(&[(0x81, 0xCE), (0x51, 0xAA), (0x81, 0xD6)], 0x0500, -1, 0x0A, 0x0A, 0, 1.498, eff_pitch, 1));
    assert!(cands.len() >= 16);

    for (tag, wav) in [("quiet", &quiet_wav), ("silent", &silent_wav)] {
        let rf = compute_drum_audio_features(wav, sr);
        let gpu_losses = eval_drum_cands(&cands, None, eff_pitch, gate_long, gate_short, n_target, &rf, &renderer, true);
        let mut saw_sentinel = false;
        let mut saw_attenuated = false;
        let mut c1_peak = 0.0f32;
        for (ci, g) in cands.iter().enumerate() {
            let cpu_l = eval_drum_dual_gate(g, None, eff_pitch, gate_long, gate_short, n_target, &rf, &renderer);
            if tag == "quiet" && (cpu_l - 100.0).abs() < 1e-4 {
                saw_sentinel = true;
            }
            if tag == "silent" && cpu_l.abs() < 1e-4 {
                saw_sentinel = true;
            }
            if tag == "quiet" && ci == 1 {
                let target_sec = n_target as f64 / (sr as f64);
                let (dry, n_fr, has_t0, _) = renderer.synthesize_prefilter_dry_with_len_ex(
                    g, crate::sid_model::SynthNoteParams::new(eff_pitch, gate_long, 1.0, 1), true, true, Some(target_sec + 0.025));
                let mut cw = renderer.apply_filter_to_dry_ex(&dry, n_fr, has_t0, None, g.role_ch, true, true, eff_pitch);
                cw.truncate(n_target);
                c1_peak = cw.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
                if c1_peak >= 1e-4 && c1_peak < rf.peak {
                    saw_attenuated = true;
                }
            }
            assert!(gpu_losses[ci].is_finite(), "{tag} c={ci}: GPU loss not finite");
            assert!(
                (gpu_losses[ci] - cpu_l).abs() < 2e-2,
                "{tag} c={ci}: GPU={} vs CPU={} diff={}",
                gpu_losses[ci],
                cpu_l,
                (gpu_losses[ci] - cpu_l).abs()
            );
        }
        assert!(saw_sentinel, "{tag}: expected silent candidate sentinel to trigger");
        if tag == "quiet" {
            assert!(saw_attenuated, "quiet: expected slow-attack candidate 1e-4 <= peak={c1_peak:.5} < rf.peak={:.4}", rf.peak);
        }
    }
}

#[test]
fn test_stage7_drum_hf5_chatter_short_flat_and_gpu_parity() {
    fn build_gpu_job(
        renderer: &FastGt2SidRenderer,
        g: &SidGenome,
        filt: Option<&FilterSpec>,
        pitch: i32,
        gate: f64,
        n_target: usize,
    ) -> (crate::cuda_backend::GpuNoteJob, usize) {
        let mut g_tmp = *g;
        g_tmp.role_ch = 2;
        let vf = renderer.build_voice_frames_ex(
            &g_tmp,
            pitch,
            gate,
            1.0,
            1,
            true,
            Some(n_target as f64 / renderer.sr as f64 + 0.025),
            None,
            0.0,
        );
        let nf = vf.n_frames;
        let voice_bit = 1u8 << (g_tmp.role_ch & 0x07);
        let voice_is_filtered = filt.is_some_and(|sf| {
            crate::sid_model::filter_is_active_for_voice_bit(sf, voice_bit)
        });
        let (frame_cut, frame_res, mut frame_fmode) = if voice_is_filtered {
            renderer.compute_filter_frames_raw(filt, nf, pitch)
        } else {
            (vec![0xFF; nf], vec![0; nf], vec![0x90; nf])
        };
        if voice_is_filtered {
            crate::sid_model::normalize_fmode_for_single_voice(&mut frame_fmode, voice_bit);
        }
        let job = crate::cuda_backend::GpuNoteJob {
            frame_ctrl: vf.frame_ctrl,
            frame_freq: vf.frame_freq,
            frame_pw: vf.frame_pw,
            frame_ad: vf.frame_ad,
            frame_sr: vf.frame_sr,
            frame_cut,
            frame_res,
            frame_fmode,
            voice_is_filtered,
            trim_test_f0: vf.has_test_f0,
            ring_mod_ratio: g_tmp.ring_mod_ratio,
            mod_ratio_end: g_tmp.mod_ratio_end,
            mod_sweep_ticks: g_tmp.mod_sweep_ticks,
        };
        (job, nf)
    }

    struct GpuBatchParityCase<'a> {
        filt: Option<&'a FilterSpec>,
        pitch: i32,
        gate: f64,
        n_target: usize,
        ref_feat: &'a DrumAudioFeatures,
        label: &'a str,
    }

    fn assert_gpu_batch_parity(
        cuda: &crate::cuda_backend::CudaResidEngine,
        renderer: &FastGt2SidRenderer,
        cands: &[SidGenome],
        case: GpuBatchParityCase<'_>,
    ) {
        let GpuBatchParityCase {
            filt,
            pitch,
            gate,
            n_target,
            ref_feat,
            label,
        } = case;
        let built: Vec<(crate::cuda_backend::GpuNoteJob, usize)> = cands
            .iter()
            .map(|g| build_gpu_job(renderer, g, filt, pitch, gate, n_target))
            .collect();
        let nf_max = built.iter().map(|(_, nf)| *nf).max().unwrap_or(1);
        let jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            built.into_iter().map(|(j, _)| j).collect();
        let n_out = nf_max * renderer.samples_per_frame;
        assert!(n_out >= n_target, "{label}: n_out={n_out} < n_target={n_target}");
        let n_eval = (n_target + renderer.samples_per_frame).min(n_out);
        let aa_decim = renderer.sr >= 44100;
        let ref_h = cuda
            .upload_drum_ref_features(std::slice::from_ref(ref_feat), renderer.sr, n_target)
            .expect("upload_drum_ref_features must succeed on GPU (no silent fallback)");
        let cfg = crate::cuda_backend::FusedBatchConfig {
            sample_rate: renderer.sr,
            is_6581: renderer.is_6581,
            aa_decimation: aa_decim,
            n_frames: nf_max,
            samples_per_frame: renderer.samples_per_frame,
            n_out_samples: n_eval,
            peak_norm: true,
        };
        let gpu_losses = cuda
            .render_fused_drum_losses_batch(&jobs, &ref_h, cands, cfg)
            .expect("render_fused_drum_losses_batch must succeed on GPU (no silent fallback)");

        let mut max_diff = 0.0f32;
        for (ci, g) in cands.iter().enumerate() {
            let cpu_l = crate::drums::features::eval_drum_at_gate(g, filt, pitch, gate, n_target, ref_feat, renderer);
            let diff = (gpu_losses[ci] - cpu_l).abs();
            if diff > max_diff {
                max_diff = diff;
            }
            assert!(
                diff < 1e-2,
                "{label} cand {ci}: GPU={} vs CPU={} diff={diff}",
                gpu_losses[ci],
                cpu_l
            );
        }
        assert!(max_diff < 1e-2, "{label}: max CPU/GPU diff too high: {max_diff}");
    }

    let sr = 22050u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 4);
    let (gt_hr, _) = compute_physical_gatetimers(4);
    let eff_pitch = 51;
    let gate_long = 0.14;
    // 1.25 s => 250 5ms frames (> previous 128-frame / 640 ms cap)
    let n_target = (1.25 * sr as f64) as usize;
    let target_sec = n_target as f64 / sr as f64;

    let bphp_filt = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xE0,
        filt_cutoff: 0x96,
        filt_res: 4,
        filt_voice_mask: 0x07,
        ..Default::default()
    };

    let mut perc51_filt = bphp_filt;
    perc51_filt.filt_res = 6;
    perc51_filt.filt_env_start = 54;
    perc51_filt.filt_env_ticks = 8;
    perc51_filt.filt_env_step = 12;

    // 1. Clean broadband noise ride reference (non-looping attack ping + noise)
    let g_clean = make_drum_genome(
        &[(0x51, 0xDF), (0x81, 0xDF)],
        0x0400,
        -1,
        0x0B,
        0x0B,
        gt_hr,
        1.498,
        eff_pitch,
        4,
    );
    let (mut w_clean, _) = renderer.synthesize_genome_with_len_ex(
        &g_clean, eff_pitch, gate_long, 1.0, 1, Some(&bphp_filt), true, false, Some(target_sec + 0.025),
    );
    w_clean.truncate(n_target);
    let f_clean = compute_drum_audio_features(&w_clean, sr);

    // 2. Exact 4x-multispeed 2-step tonal<->noise loop (10 ms period = 100 Hz, invisible to 10 ms hop!)
    let g_loop100 = make_drum_genome(
        &[(0x51, 0xDF), (0x51, 0xD8), (0x81, 0xDE)],
        0x047A,
        1,
        0x0C,
        0x0A,
        gt_hr,
        1.681,
        eff_pitch,
        4,
    );
    let (mut w_loop100, _) = renderer.synthesize_genome_with_len_ex(
        &g_loop100, eff_pitch, gate_long, 1.0, 1, Some(&perc51_filt), true, false, Some(target_sec + 0.025),
    );
    w_loop100.truncate(n_target);
    let f_loop100 = compute_drum_audio_features(&w_loop100, sr);

    // 3. Low-frequency kick must produce zero hf5_chatter (no 5 ms phase-aliasing false positive)
    let g_kick = make_drum_genome(
        &[(0x11, 0x94), (0xF2, 0x18)],
        0x0400,
        -1,
        0x06,
        0x04,
        gt_hr,
        1.498,
        36,
        4,
    );
    let (mut w_kick, _) = renderer.synthesize_genome_with_len_ex(
        &g_kick, 36, gate_long, 1.0, 1, None, true, false, Some(target_sec + 0.025),
    );
    w_kick.truncate(n_target);
    let f_kick = compute_drum_audio_features(&w_kick, sr);

    assert!(
        f_kick.hf5_chatter == 0.0,
        "Low-frequency kick must have zero hf5_chatter, got {}",
        f_kick.hf5_chatter
    );
    assert!(
        f_loop100.hf5_chatter > f_clean.hf5_chatter + 0.30,
        "100 Hz 2-step WT loop must trigger hf5_chatter (loop100={}, clean={})",
        f_loop100.hf5_chatter,
        f_clean.hf5_chatter
    );
    assert!(
        f_loop100.short_flat_p20 + 0.15 < f_clean.short_flat_p20,
        "100 Hz 2-step WT loop must drop short_flat_p20 (loop100={}, clean={})",
        f_loop100.short_flat_p20,
        f_clean.short_flat_p20
    );

    // Verify self-loss is zero and hf5/short_flat penalties are active even with fmr isolated
    let self_loss = compute_drum_patch_loss(&f_clean, &f_clean, None);
    assert!(self_loss < 1e-5, "Self-loss must remain zero, got {self_loss}");
    let mut f_loop_no_fmr = f_loop100.clone();
    f_loop_no_fmr.fine_mod_ring = f_clean.fine_mod_ring;
    let mut f_loop_clean_hf5 = f_loop_no_fmr.clone();
    f_loop_clean_hf5.hf5_chatter = f_clean.hf5_chatter;
    f_loop_clean_hf5.short_flat_p20 = f_clean.short_flat_p20;
    let isolated_hf5_sf_delta = compute_drum_patch_loss(&f_clean, &f_loop_no_fmr, Some(&g_loop100))
        - compute_drum_patch_loss(&f_clean, &f_loop_clean_hf5, Some(&g_loop100));
    assert!(
        isolated_hf5_sf_delta > 1.5,
        "hf5_chatter + short_flat_p20 alone must add strong penalty, got {isolated_hf5_sf_delta}"
    );

    // Verify continuous ramp around short_flat_p20 = 0.14 (no discontinuity)
    let mut r_lo = f_clean.clone();
    r_lo.flatness_body = 0.30;
    r_lo.short_flat_p20 = 0.1399;
    let mut r_hi = r_lo.clone();
    r_hi.short_flat_p20 = 0.1401;
    let mut c_zero = r_lo.clone();
    c_zero.short_flat_p20 = 0.0;
    let jump = (compute_drum_patch_loss(&r_hi, &c_zero, None)
        - compute_drum_patch_loss(&r_lo, &c_zero, None))
    .abs();
    assert!(jump < 0.02, "short_flat_p20 ramp must be continuous at 0.14, got jump={jump}");

    // 4. Direct GPU parity (no silent CPU fallback) across 1.25 s, perc51_filt, kick, short edge, and 48 kHz
    if let Some(cuda) = crate::cuda_backend::require_cuda_engine_or_skip(
        "test_stage7_drum_hf5_chatter_short_flat_and_gpu_parity",
    ) {
        assert!(cuda.has_drum_loss_gpu(), "PTX must expose drum loss GPU kernel");
        let mut cands = vec![g_clean, g_loop100, g_kick];
        for k in 0..13u8 {
            let g_pad = match k % 3 {
                0 => make_drum_genome(&[(0x81, 0xD2 + (k & 7))], 0x0400, -1, 0x09, 0x09, gt_hr, 1.498, eff_pitch, 4),
                1 => make_drum_genome(&[(0x41, 0xDC), (0x21, 0xDA), (0x81, 0xD8)], 0x0400, 1, 0x09, 0xAA, gt_hr, 1.498, eff_pitch, 4),
                _ => make_drum_genome(&[(0x51, 0xD8), (0x81, 0xDC)], 0x0400, -1, 0x0A, 0x08, gt_hr, 1.498, eff_pitch, 4),
            };
            cands.push(g_pad);
        }

        // a) perc51_filt over 1.25 s (250 5ms frames)
        assert_gpu_batch_parity(
            cuda.eng,
            &renderer,
            &cands,
            GpuBatchParityCase {
                filt: Some(&perc51_filt),
                pitch: eff_pitch,
                gate: gate_long,
                n_target,
                ref_feat: &f_clean,
                label: "sr22050_perc51_filt_1.25s",
            },
        );
        // b) unfiltered kick (hf5_chatter == 0.0)
        assert_gpu_batch_parity(
            cuda.eng,
            &renderer,
            &[g_kick],
            GpuBatchParityCase {
                filt: None,
                pitch: 36,
                gate: gate_long,
                n_target: (1.0 * sr as f64) as usize,
                ref_feat: &f_kick,
                label: "sr22050_kick_unfilt",
            },
        );
        // c) short edge case (n_frames <= 7)
        let n_short = (0.030 * sr as f64) as usize;
        let f_short = compute_drum_audio_features(&w_clean[..n_short], sr);
        assert_eq!(f_short.hf5_chatter, 0.0);
        assert_eq!(f_short.short_flat_p20, 0.0);
        assert_gpu_batch_parity(
            cuda.eng,
            &renderer,
            &[g_clean, g_loop100],
            GpuBatchParityCase {
                filt: Some(&bphp_filt),
                pitch: eff_pitch,
                gate: gate_long,
                n_target: n_short,
                ref_feat: &f_short,
                label: "sr22050_short_edge",
            },
        );
        // d) second sample rate (48 kHz, hop5 = 240)
        let sr48 = 48000u32;
        let renderer48 = FastGt2SidRenderer::new(sr48, false, 4);
        let n_48 = (0.90 * sr48 as f64) as usize;
        let (mut w_clean48, _) = renderer48.synthesize_genome_with_len_ex(
            &g_clean, eff_pitch, gate_long, 1.0, 1, Some(&bphp_filt), true, true, Some(0.925),
        );
        w_clean48.truncate(n_48);
        let f_clean48 = compute_drum_audio_features(&w_clean48, sr48);
        assert_gpu_batch_parity(
            cuda.eng,
            &renderer48,
            &[g_clean, g_loop100],
            GpuBatchParityCase {
                filt: Some(&perc51_filt),
                pitch: eff_pitch,
                gate: gate_long,
                n_target: n_48,
                ref_feat: &f_clean48,
                label: "sr48000_perc51_filt",
            },
        );
        // e) long tail exceeding DRUM_MAX_HF5_FRAMES (1.80 s = 360 raw 5ms frames, capped at 320)
        let n_cap = (1.80 * sr as f64) as usize;
        let (mut w_clean_cap, _) = renderer.synthesize_genome_with_len_ex(
            &g_clean, eff_pitch, 1.70, 1.0, 1, Some(&bphp_filt), true, true, Some(1.80),
        );
        w_clean_cap.truncate(n_cap);
        let f_clean_cap = compute_drum_audio_features(&w_clean_cap, sr);
        assert_gpu_batch_parity(
            cuda.eng,
            &renderer,
            &[g_clean, g_loop100],
            GpuBatchParityCase {
                filt: Some(&perc51_filt),
                pitch: eff_pitch,
                gate: 1.70,
                n_target: n_cap,
                ref_feat: &f_clean_cap,
                label: "sr22050_hf5_cap_320",
            },
        );
        // f) 96 kHz sample rate (hop5 = 480, hf5_win = 512)
        let sr96 = 96000u32;
        let renderer96 = FastGt2SidRenderer::new(sr96, false, 4);
        let n_96 = (0.20 * sr96 as f64) as usize;
        let (mut w_clean96, _) = renderer96.synthesize_genome_with_len_ex(
            &g_clean, eff_pitch, 0.16, 1.0, 1, Some(&bphp_filt), true, true, Some(0.22),
        );
        w_clean96.truncate(n_96);
        let f_clean96 = compute_drum_audio_features(&w_clean96, sr96);
        assert_gpu_batch_parity(
            cuda.eng,
            &renderer96,
            &[g_clean, g_loop100],
            GpuBatchParityCase {
                filt: Some(&perc51_filt),
                pitch: eff_pitch,
                gate: 0.16,
                n_target: n_96,
                ref_feat: &f_clean96,
                label: "sr96000_perc51_filt",
            },
        );
    }
}

    #[test]
    fn build_drum_candidate_genomes_scales_multispeed_and_stays_clean() {
        let c0 = crate::drums::build_drum_candidate_genomes(42, 0);
        let c1 = crate::drums::build_drum_candidate_genomes(42, 1);
        let c4 = crate::drums::build_drum_candidate_genomes(42, 4);
        assert!(!c0.is_empty() && !c1.is_empty());
        assert!(
            c4.len() > c1.len(),
            "4x multispeed ({}) must emit extra sub-tick archetypes over 1x ({})",
            c4.len(),
            c1.len()
        );
        for cands in [&c0, &c1, &c4] {
            assert!(cands.iter().all(|g| g.wt_len >= 1 && g.wt_len <= 16));
            assert!(cands.iter().any(|g| (0..(g.wt_len as usize)).any(|i| g.wt_wave[i] == 0xF5 || g.wt_wave[i] == 0xF6)));
            assert!(cands.iter().any(|g| (0..(g.wt_len as usize)).any(|i| g.wt_wave[i] == 0xF1 || g.wt_wave[i] == 0xF2)));
        }
        let no_mod = crate::drums::build_drum_candidate_genomes_no_mod(42, 1);
        assert_eq!(c1.len(), no_mod.len());
    }

    #[test]
    fn eval_drum_cross_sid_loss_handles_edge_inputs_and_1_2_3_layers() {
        let sr = 22_050_u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let g1 = make_drum_genome(
            &[(0x81, 0xC4), (0x11, 0x98), (0x11, 0x8C)],
            0x0400,
            -1,
            0x06,
            0x05,
            2,
            1.498,
            36,
            1,
        );
        let g2 = make_drum_genome(
            &[(0x81, 0xD2), (0x41, 0xA8)],
            0x0500,
            -1,
            0x08,
            0x06,
            2,
            1.498,
            36,
            1,
        );
        let g3 = make_drum_genome(&[(0x11, 0x92)], 0x0400, -1, 0x04, 0x08, 2, 1.498, 36, 1);
        let f1 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x68,
            filt_res: 0x04,
            filt_voice_mask: 0x01,
            ..Default::default()
        };
        let (mut ref_wav, _) = renderer.synthesize_genome_with_len_ex(
            &g1,
            36,
            0.14,
            1.0,
            1,
            Some(&f1),
            true,
            false,
            Some(0.25),
        );
        ref_wav.truncate((0.25 * sr as f64) as usize);
        let sample = NoteSample {
            midi_pitch: 36,
            gate_sec: 0.14,
            velocity_dyn: 1.0,
        };

        // Edge cases
        assert_eq!(eval_drum_cross_sid_loss(&[], &sample, &[(&g1, None, 0.0, 15)], sr, false, 1, false), -1.0);
        assert_eq!(eval_drum_cross_sid_loss(&ref_wav, &sample, &[], sr, false, 1, false), -1.0);

        // 1-layer self-eval (with gate_sec=0.08 so dual-gate doesn't compare 80ms vs 140ms)
        let sample_short = NoteSample {
            midi_pitch: 36,
            gate_sec: 0.08,
            velocity_dyn: 1.0,
        };
        let (mut ref_wav_short, _) = renderer.synthesize_genome_with_len_ex(
            &g1,
            36,
            0.08,
            1.0,
            1,
            Some(&f1),
            true,
            false,
            Some(0.25),
        );
        ref_wav_short.truncate((0.25 * sr as f64) as usize);
        let l1 = eval_drum_cross_sid_loss(&ref_wav_short, &sample_short, &[(&g1, Some(&f1), 0.0, 15)], sr, false, 1, false);
        assert!(l1.is_finite() && l1 < 0.05, "1-layer self loss should be near 0, got {l1}");

        // 2-layer & 3-layer finite positive evaluation
        let l2 = eval_drum_cross_sid_loss(
            &ref_wav_short,
            &sample_short,
            &[(&g1, Some(&f1), 0.0, 15), (&g2, None, 0.0, 8)],
            sr,
            false,
            1,
            false,
        );
        let l3 = eval_drum_cross_sid_loss(
            &ref_wav_short,
            &sample_short,
            &[(&g1, Some(&f1), 0.0, 12), (&g2, None, 0.0, 8), (&g3, None, 5.0, 6)],
            sr,
            false,
            1,
            false,
        );
        assert!(l2.is_finite() && l2 > l1);
        assert!(l3.is_finite() && l3 > l1);
    }

    #[test]
    fn optimize_drum_all_tiers_same_chip_2v_and_cross_sid_3v_invariants() {
        let sr = 22_050_u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let g_seed = make_drum_genome(
            &[(0x81, 0xC6), (0x41, 0xA8), (0x11, 0x94)],
            0x0500,
            -1,
            0x06,
            0x06,
            2,
            1.498,
            38,
            1,
        );
        let f_ref = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xB0,
            filt_cutoff: 0x70,
            filt_res: 0x05,
            filt_voice_mask: 0x01,
            ..Default::default()
        };
        let (mut ref_wav, _) = renderer.synthesize_genome_with_len_ex(
            &g_seed,
            38,
            0.14,
            1.0,
            1,
            Some(&f_ref),
            true,
            true,
            Some(0.24),
        );
        ref_wav.truncate((0.24 * sr as f64) as usize);

        let all = optimize_drum_all_tiers_ex(
            &ref_wav,
            0.14,
            38,
            sr,
            false,
            1,
            2,
            0xDEAD_BEEF,
            true,
            true,
            true,
            &g_seed,
        );
        let dry_g = all.dry_genome;
        let dry_loss = all.dry_loss;
        let res2 = all.cross_2v;
        let res_sc2 = all.same_chip_2v;
        let res_sc3 = all.same_chip_3v;
        let res3 = all.cross_3v;
        assert!(dry_g.wt_len >= 1);
        assert!(dry_loss.is_finite() && dry_loss >= 0.0);
        assert!(res2.loss_1v.is_finite() && res2.loss_2sid.is_finite());
        assert!(res_sc2.loss_2sid.is_finite());
        assert!(res_sc3.loss_3sid.is_finite());
        assert!(res3.loss_3sid.is_finite());
        if res_sc2.has_2sid != 0 {
            assert_eq!(res_sc2.f2.filt_enabled, 0, "same-chip 2V secondary layer must be unfiltered");
        }
        if res_sc3.has_3sid != 0 {
            assert_eq!(res_sc3.vol1, 15);
            assert_eq!(res_sc3.vol2, 15);
            assert_eq!(res_sc3.detune1_cents, 0.0);
            if res_sc3.vol3 == 0 {
                assert!(
                    super::multi_layer::drum_genome_has_mod_bits(&res_sc3.g1),
                    "2-layer SameChip3v must carry RingMod/HardSync bits on Layer 0"
                );
                assert!(
                    !super::multi_layer::drum_genome_has_mod_bits(&res_sc3.g2),
                    "2-layer SameChip3v must not carry RingMod/HardSync bits on Layer 1"
                );
            } else {
                assert_eq!(res_sc3.vol3, 15);
                assert!(!super::multi_layer::drum_genome_has_mod_bits(&res_sc3.g1));
                assert!(!super::multi_layer::drum_genome_has_mod_bits(&res_sc3.g2));
                assert!(!super::multi_layer::drum_genome_has_mod_bits(&res_sc3.g3));
            }
        }

        // Also test direct optimize_drum_same_chip_2v & optimize_drum_cross_sid_3v(_ex)
        let sample = NoteSample {
            midi_pitch: 38,
            gate_sec: 0.14,
            velocity_dyn: 1.0,
        };
        // Force a 2SID candidate so direct 2V/3V polishers exercise their full pipeline
        let mut res2_forced = res2;
        if res2_forced.has_2sid == 0 {
            res2_forced.has_2sid = 1;
            res2_forced.vol2 = 8;
            res2_forced.g2 = g_seed;
        }
        let sc2_direct = optimize_drum_same_chip_2v(&ref_wav, &sample, &res2_forced, sr, false, 1);
        assert!(sc2_direct.loss_2sid.is_finite());
        assert_eq!(sc2_direct.f2.filt_enabled, 0);

        let r3_default = optimize_drum_cross_sid_3v(&ref_wav, &sample, &res2_forced, sr, false, 1);
        let r3_ex = optimize_drum_cross_sid_3v_ex(&ref_wav, &sample, &res2_forced, 12, sr, false, 1);
        assert!(r3_default.loss_3sid.is_finite());
        assert!(r3_ex.loss_3sid.is_finite());
        if r3_ex.has_3sid != 0 {
            assert!((1..=15).contains(&r3_ex.vol1));
            assert!((1..=15).contains(&r3_ex.vol2));
            assert!((1..=15).contains(&r3_ex.vol3));
        }
    }

    #[test]
    fn test_drum_same_chip_3v_ringmod_plus_noise_is_hardware_legal_and_beats_1v() {
        let sr = 24_000u32;
        let ms = 1;
        let pitch = 67; // G4 cowbell/metallic percussion range
        let gate_sec = 0.14f64;
        let total_sec = 0.30f64;
        let n_target = (total_sec * sr as f64) as usize;
        let renderer = FastGt2SidRenderer::new(sr, false, ms);

        // Build synthetic metallic RingMod(2V) + Noise(1V) bell target on 1 SID chip.
        let mut g_rm = SidGenome {
            ad: 0x06,
            sr: 0x05,
            gatetimer: 0x02,
            firstwave: 0x09,
            wt_len: 1,
            wt_loop: -1,
            pt_init: 0x0400,
            ring_mod_ratio: 1.618,
            ..Default::default()
        };
        g_rm.wt_wave[0] = 0x15; // Triangle + RingMod
        g_rm.wt_note[0] = 0x80 | ((pitch - 12) as u8);

        let mut g_noise = SidGenome {
            ad: 0x04,
            sr: 0x04,
            gatetimer: 0x02,
            firstwave: 0x09,
            wt_len: 1,
            wt_loop: -1,
            pt_init: 0x0400,
            ring_mod_ratio: 1.498,
            ..Default::default()
        };
        g_noise.wt_wave[0] = 0x81; // Noise burst
        g_noise.wt_note[0] = 0xD8;

        let (d_rm, nf_rm, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            &g_rm, pitch, gate_sec, 1.0, 1, true, 0.0, false, Some(total_sec + 0.025),
        );
        let (d_ns, nf_ns, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            &g_noise, pitch, gate_sec, 1.0, 1, true, 0.0, false, Some(total_sec + 0.025),
        );
        let mut ref_wav = renderer.apply_shared_single_sid_filter_ex(
            &[(&d_rm, 1.0), (&d_ns, 1.0)],
            nf_rm.max(nf_ns),
            None,
            0x00,
            false,
            pitch,
        );
        ref_wav.truncate(n_target);

        let sample = NoteSample {
            midi_pitch: pitch,
            gate_sec: gate_sec as f32,
            velocity_dyn: 1.0,
        };
        // Give a deliberately dry 1V triangle seed (high loss vs RingMod+Noise metallic target).
        let mut g_1v = g_noise;
        g_1v.wt_wave[0] = 0x11;
        g_1v.wt_note[0] = 0x80 | ((pitch - 12) as u8);
        let ref_feat = compute_drum_audio_features(&ref_wav, sr);
        let y_1v = render_drum_wav_for_gate(&g_1v, None, pitch, gate_sec, n_target, &renderer);
        let loss_1v = compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&y_1v, sr), None);

        let res2_dry = Drum2SidResult {
            g1: g_1v,
            f1: FilterSpec::default(),
            loss_1v,
            has_2sid: 0,
            vol2: 0,
            _pad0: 0,
            g2: SidGenome::default(),
            f2: FilterSpec::default(),
            loss_2sid: loss_1v,
            detune2_cents: 0.0,
        };
        let sc2_empty = res2_dry;
        let r3_empty = Drum3SidResult::default();

        let sc3 = optimize_drum_same_chip_3v(
            &ref_wav, &sample, &res2_dry, &sc2_empty, &r3_empty, sr, false, ms,
        );
        assert_eq!(sc3.has_3sid, 1, "expected SameChip3v RingMod+1V to improve metallic target");
        assert!(
            sc3.loss_3sid <= loss_1v - 0.010,
            "expected SameChip3v ({:.4}) to beat 1V ({:.4}) by >= 0.010",
            sc3.loss_3sid,
            loss_1v
        );
        assert_eq!(sc3.vol1, 15);
        assert_eq!(sc3.vol2, 15);
        assert_eq!(sc3.vol3, 0, "expected 2-layer RingMod(2V)+1V marker (vol3 == 0)");
        assert_eq!(sc3.detune1_cents, 0.0);
        assert!(
            super::multi_layer::drum_genome_has_mod_bits(&sc3.g1),
            "Layer 0 must carry RingMod/HardSync bits"
        );
        assert!(
            !super::multi_layer::drum_genome_has_mod_bits(&sc3.g2),
            "Layer 1 must NOT carry RingMod/HardSync bits"
        );
        // Shared $D417 filter invariant: if both layers are filtered, FilterSpec must match exactly.
        if sc3.f1.filt_enabled != 0 && sc3.f2.filt_enabled != 0 {
            assert_eq!(sc3.f1, sc3.f2, "shared $D417 filter must be identical across filtered layers");
        }
        // Verify opt-in gating: enable_same_chip_mv=false must never emit SameChip3v.
        let disabled = optimize_drum_all_tiers_ex(
            &ref_wav,
            gate_sec as f32,
            pitch,
            sr,
            false,
            ms,
            2,
            0xCAFE_1234,
            false,
            false,
            false,
            &g_1v,
        );
        assert_eq!(disabled.same_chip_3v.has_3sid, 0, "SameChip3v must remain disabled without --same-chip-mv");
        assert_eq!(disabled.same_chip_2v.has_2sid, 0, "SameChip2v must remain disabled without --same-chip-mv");
    }

    #[test]
    fn test_drum_same_chip_3v_independent_branch_strips_all_mod_bits_and_shares_filter() {
        let sr = 24_000u32;
        let ms = 1;
        let pitch = 48;
        let gate_sec = 0.14f64;
        let total_sec = 0.28f64;
        let n_target = (total_sec * sr as f64) as usize;
        let renderer = FastGt2SidRenderer::new(sr, false, ms);

        let make_v = |w: u8, n: u8, ad: u8| {
            let mut g = SidGenome {
                ad,
                sr: 0x05,
                gatetimer: 0x02,
                firstwave: 0x09,
                wt_len: 1,
                wt_loop: -1,
                pt_init: 0x0400,
                ring_mod_ratio: 1.498,
                ..Default::default()
            };
            g.wt_wave[0] = w;
            g.wt_note[0] = n;
            g
        };
        let g1 = make_v(0x11, 0x80 | 36, 0x06);
        let g2 = make_v(0x41, 0x80 | 48, 0x05);
        let g3 = make_v(0x81, 0xD8, 0x04);
        let shared_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x58,
            filt_res: 0x04,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let (d1, n1, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            &g1, pitch, gate_sec, 1.0, 1, true, 0.0, false, Some(total_sec + 0.025),
        );
        let (d2, n2, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            &g2, pitch, gate_sec, 1.0, 1, true, 0.0, false, Some(total_sec + 0.025),
        );
        let (d3, n3, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            &g3, pitch, gate_sec, 1.0, 1, true, 0.0, false, Some(total_sec + 0.025),
        );
        let mut ref_wav = renderer.apply_shared_single_sid_filter_ex(
            &[(&d1, 1.0), (&d2, 1.0), (&d3, 1.0)],
            n1.max(n2).max(n3),
            Some(&shared_f),
            0x03,
            false,
            pitch,
        );
        ref_wav.truncate(n_target);

        let sample = NoteSample {
            midi_pitch: pitch,
            gate_sec: gate_sec as f32,
            velocity_dyn: 1.0,
        };
        let res2_high = Drum2SidResult {
            g1,
            f1: shared_f,
            loss_1v: 99.0,
            has_2sid: 1,
            vol2: 15,
            _pad0: 0,
            g2,
            f2: shared_f,
            loss_2sid: 99.0,
            detune2_cents: 0.0,
        };
        // Inject illegal mod bits on input to verify Branch A strictly strips all 3 layers.
        let mut g1_mod = g1;
        g1_mod.wt_wave[0] |= 0x04;
        let mut g2_mod = g2;
        g2_mod.wt_wave[0] |= 0x02;
        let mut g3_mod = g3;
        g3_mod.wt_wave[0] |= 0x06;
        let res3_in = Drum3SidResult {
            g1: g1_mod,
            f1: shared_f,
            g2: g2_mod,
            f2: shared_f,
            g3: g3_mod,
            f3: FilterSpec::default(),
            detune1_cents: 0.0,
            detune2_cents: 0.0,
            detune3_cents: 0.0,
            loss_2sid: 99.0,
            loss_3sid: 5.0,
            vol1: 15,
            vol2: 15,
            vol3: 15,
            has_3sid: 1,
        };
        let sc3 = optimize_drum_same_chip_3v(
            &ref_wav, &sample, &res2_high, &res2_high, &res3_in, sr, false, ms,
        );
        assert_eq!(sc3.has_3sid, 1);
        assert_eq!(sc3.vol1, 15);
        assert_eq!(sc3.vol2, 15);
        if sc3.vol3 != 0 {
            assert_eq!(sc3.vol3, 15);
            assert!(!super::multi_layer::drum_genome_has_mod_bits(&sc3.g1));
            assert!(!super::multi_layer::drum_genome_has_mod_bits(&sc3.g2));
            assert!(!super::multi_layer::drum_genome_has_mod_bits(&sc3.g3));
            let active_filters: Vec<FilterSpec> = [sc3.f1, sc3.f2, sc3.f3]
                .into_iter()
                .filter(|f| f.filt_enabled != 0)
                .collect();
            for w in active_filters.windows(2) {
                assert_eq!(w[0], w[1], "all filtered voices on 1 SID must share identical FilterSpec");
            }
        } else {
            assert!(super::multi_layer::drum_genome_has_mod_bits(&sc3.g1));
            assert!(!super::multi_layer::drum_genome_has_mod_bits(&sc3.g2));
        }
    }

    #[test]
    fn test_issue85_delayed_swell_delay_frames_and_long_gate() {
        let sr = 22_050_u32;
        let dur_sec = 2.0_f64;
        let n = (dur_sec * sr as f64) as usize;
        let mut wav = vec![0.0f32; n];
        // Silent lead-in 0..280 ms, bell-tree chime swell peaking at ~480 ms and ringing past 1.8 s
        for (i, s) in wav.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            if t < 0.28 {
                continue;
            }
            let dt = t - 0.28;
            let env = (1.0 - (-dt * 8.0).exp()) * (-((t - 0.48).max(0.0)) * 1.4).exp();
            let sig = 0.65 * (std::f64::consts::TAU * 2100.0 * dt).sin()
                + 0.45 * (std::f64::consts::TAU * 3450.0 * dt).sin();
            *s = (env * sig) as f32;
        }

        let df_1x = super::multi_layer::detect_drum_signal_delay_frames(&wav, sr, 1);
        let df_4x = super::multi_layer::detect_drum_signal_delay_frames(&wav, sr, 4);
        assert!(
            df_1x.iter().any(|&d| d > 12),
            "expected delayed swell delay > 12 frames (>240 ms) at 1x, got {:?}",
            df_1x
        );
        assert!(df_1x.iter().all(|&d| (1..=49).contains(&d)));
        assert!(df_4x.iter().all(|&d| (1..=49).contains(&d)));

        let max_df = *df_1x.iter().max().unwrap();
        let base_g = make_drum_genome(&[(0x11, 0xC8)], 0x0400, -1, 0x08, 0x99, 2, 1.498, 72, 1);
        let delayed_g = crate::sid_model::with_silent_delay(&base_g, max_df);
        assert_eq!(delayed_g.wt_wave[0], 0xE0);
        assert!(delayed_g.wt_len <= 16);

        // Gate > 1.50 s must NOT be clamped to 1.50 s on long sustained chimes
        let sust_g = make_drum_genome(&[(0x11, 0xC8)], 0x0400, -1, 0x04, 0xF2, 2, 1.498, 72, 1);
        let s_150 = NoteSample { midi_pitch: 72, gate_sec: 1.50, velocity_dyn: 1.0 };
        let s_200 = NoteSample { midi_pitch: 72, gate_sec: 2.00, velocity_dyn: 1.0 };
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let (ref_long, _) = renderer.synthesize_genome_with_len_ex(
            &sust_g, 72, 2.00, 1.0, 1, None, true, false, Some(2.20),
        );
        let l_150 = eval_drum_cross_sid_loss(&ref_long, &s_150, &[(&sust_g, None, 0.0, 15)], sr, false, 1, false);
        let l_200 = eval_drum_cross_sid_loss(&ref_long, &s_200, &[(&sust_g, None, 0.0, 15)], sr, false, 1, false);
        assert!(
            l_200 < l_150,
            "gate_sec=2.00 (loss={:.4}) must outperform clamped gate_sec=1.50 (loss={:.4}) on a 2.0 s reference",
            l_200,
            l_150
        );

        // CrossSid L2 pool must include 0xF5/0xF6 ADSR re-trigger chime seeds without mod bits
        let y1_empty = vec![0.0f32; n];
        let (g2_pool, _) = super::multi_layer::build_drum_l2_seed_groups(
            &base_g, &wav, &y1_empty, sr, dur_sec, 72, 1, 2, 60, false,
        );
        assert!(
            g2_pool.iter().any(|(g, _, _)| (0..(g.wt_len as usize)).any(|i| g.wt_wave[i] == 0xF5 || g.wt_wave[i] == 0xF6)),
            "delayed high chime swell must emit 0xF5/0xF6 re-trigger seeds"
        );
        assert!(
            g2_pool.iter().all(|(g, _, _)| !super::multi_layer::drum_genome_has_mod_bits(g)),
            "CrossSid L2 seeds must never carry RingMod/HardSync bits"
        );
    }

    #[test]
    fn test_issue85_top3_inharmonic_partial_extraction_and_l2_seeds() {
        let sr = 44_100_u32;
        let n = (0.45 * sr as f64) as usize;
        let mut wav = vec![0.0f32; n];
        // PERC81 Open Triangle class: 3 strongly inharmonic partials
        let freqs = [2167.0_f64, 4750.0_f64, 10_533.0_f64];
        let amps = [0.55_f64, 0.38_f64, 0.25_f64];
        for (i, s) in wav.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            let env = (-t * 5.0).exp();
            let v: f64 = freqs
                .iter()
                .zip(amps.iter())
                .map(|(&f, &a)| a * (std::f64::consts::TAU * f * t).sin())
                .sum();
            *s = (env * v) as f32;
        }

        let partials = super::seeds::extract_top_inharmonic_partials(&wav, sr, 3);
        assert_eq!(partials.len(), 3, "expected 3 partials, got {:?}", partials);
        for target in freqs {
            assert!(
                partials.iter().any(|p| (p.freq_hz - target).abs() <= 25.0),
                "missing partial near {:.1} Hz in {:?}",
                target,
                partials
            );
        }

        let g1 = make_drum_genome(&[(0x11, 0xD2)], 0x0400, -1, 0x06, 0x06, 2, 1.498, 84, 1);
        let y1 = vec![0.0f32; n];
        let (g2_pool, _) = super::multi_layer::build_drum_l2_seed_groups(
            &g1, &wav, &y1, sr, 0.45, 84, 1, 2, 72, false,
        );
        assert!(
            g2_pool.iter().any(|(g, _, flist)| {
                g.wt_wave[0] == 0x41 && g.pt_init <= 0x0048 && flist.iter().any(|f| f.filt_mode == 0xA0)
            }),
            "expected narrow needle-pulse + bandpass filter seeds for >3.8 kHz inharmonic partials"
        );
        assert!(
            g2_pool.iter().all(|(g, _, _)| !super::multi_layer::drum_genome_has_mod_bits(g)),
            "CrossSid L2 seeds must never carry RingMod/HardSync bits"
        );
    }

    #[test]
    fn test_issue85_ringmod_sum_frequency_seed_for_5567hz_peak() {
        let target_hz = 5567.0_f64;
        let pairs = super::seeds::compute_ring_mod_sum_pairs(target_hz);
        assert!(!pairs.is_empty(), "expected RingMod sum pairs for 5567 Hz");
        let scale = crate::sid_model::PAL_SID_FREQ_SCALE;
        for p in &pairs {
            let note_idx = p.carrier_note_byte & 0x7F;
            assert!((6..=95).contains(&note_idx));
            assert!((0.35..=14.0).contains(&p.ring_mod_ratio));
            let c_word = crate::sid_model::gt2_note_to_freq_word(note_idx as i32) as f64;
            let mod_word = (c_word * (p.ring_mod_ratio as f64)).round() as i64;
            assert!((1..=65535).contains(&mod_word));
            let f_c = c_word * scale;
            let f_m = (mod_word as f64) * scale;
            assert!(
                ((f_c + f_m) - target_hz).abs() <= 80.0,
                "sum {:.1} Hz deviates too far from {:.1} Hz",
                f_c + f_m,
                target_hz
            );
        }

        // Synthesize narrowband 5567 Hz metronome bell (PERC34 class) at 44.1 kHz
        let sr = 44_100_u32;
        let n = (0.28 * sr as f64) as usize;
        let mut wav = vec![0.0f32; n];
        for (i, s) in wav.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            *s = (0.85 * (-t * 14.0).exp() * (std::f64::consts::TAU * target_hz * t).sin()) as f32;
        }
        let sample = NoteSample { midi_pitch: 95, gate_sec: 0.14, velocity_dyn: 1.0 };
        let g_1v = make_drum_genome(&[(0x11, 0xDF)], 0x0400, -1, 0x06, 0x06, 2, 1.498, 95, 1);
        let res2_dry = Drum2SidResult {
            g1: g_1v,
            f1: FilterSpec::default(),
            loss_1v: 99.0,
            has_2sid: 0,
            vol2: 0,
            _pad0: 0,
            g2: SidGenome::default(),
            f2: FilterSpec::default(),
            loss_2sid: 99.0,
            detune2_cents: 0.0,
        };
        let r3_empty = Drum3SidResult {
            g1: g_1v,
            f1: FilterSpec::default(),
            loss_2sid: 99.0,
            loss_3sid: 99.0,
            vol1: 15,
            vol2: 0,
            vol3: 0,
            has_3sid: 0,
            ..Drum3SidResult::default()
        };
        let sc2_empty = optimize_drum_same_chip_2v(&wav, &sample, &res2_dry, sr, false, 1);
        assert_eq!(
            sc2_empty.has_2sid, 0,
            "SameChip2v (Voices=2) must never pack a 3-voice RingMod+L1 patch"
        );
        let sc3 = optimize_drum_same_chip_3v(
            &wav, &sample, &res2_dry, &sc2_empty, &r3_empty, sr, false, 1,
        );
        assert_eq!(sc3.has_3sid, 1, "SameChip3v Branch B must engage for narrowband 5567 Hz bell");
        assert_eq!(sc3.vol3, 0, "PERC34 RingMod+L1 must run as 2-layer Branch B (vol3==0, Voices=3)");
        assert!(
            super::multi_layer::drum_genome_has_mod_bits(&sc3.g1),
            "RingMod must live strictly on Layer 0 of SameChip3v"
        );
        assert!(
            !super::multi_layer::drum_genome_has_mod_bits(&sc3.g2),
            "Layer 1 of SameChip3v must never carry RingMod/HardSync bits"
        );
    }

    #[test]
    fn test_issue85_early_gateoff_click_seed_for_short_1000hz_impulse() {
        let sr = 44_100_u32;
        let n = (0.25 * sr as f64) as usize;
        let mut click_wav = vec![0.0f32; n];
        // PERC33 class: < 25 ms resonant impulse at 1000 Hz (high crest factor)
        for (i, s) in click_wav.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            if t < 0.022 {
                let env = (-t * 145.0).exp();
                *s = (0.95 * env * (std::f64::consts::TAU * 1000.0 * t).sin()) as f32;
            }
        }
        for ms in [0, 1, 2, 4] {
            let (gt_hr, _) = compute_physical_gatetimers(ms);
            let seeds = super::seeds::build_early_gateoff_click_seeds(&click_wav, sr, 60, ms, gt_hr);
            assert!(!seeds.is_empty(), "expected early-GateOff seeds at ms={}", ms);
            for g in &seeds {
                assert_eq!(g.wt_loop, -1);
                assert!((2..=16).contains(&g.wt_len));
                assert_eq!((g.ad >> 4) & 0x0F, 0, "click seed must have A=0");
                assert!((g.sr & 0x0F) <= 3, "click seed must have R<=3");
                let wt_len = g.wt_len as usize;
                let has_gate_on = (0..wt_len).any(|i| (0x10..0xF0).contains(&g.wt_wave[i]) && (g.wt_wave[i] & 1) == 1);
                let has_gate_off = (0..wt_len).any(|i| (0x10..0xF0).contains(&g.wt_wave[i]) && (g.wt_wave[i] & 1) == 0);
                assert!(has_gate_on && has_gate_off, "expected GateOn->GateOff pair in {:?}", &g.wt_wave[..wt_len]);
            }
        }

        // Long sustained 1000 Hz tone must NOT trigger ultra-short click seeds
        let mut long_wav = vec![0.0f32; n];
        for (i, s) in long_wav.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            *s = (0.5 * (std::f64::consts::TAU * 1000.0 * t).sin()) as f32;
        }
        let (gt_hr, _) = compute_physical_gatetimers(1);
        assert!(
            super::seeds::build_early_gateoff_click_seeds(&long_wav, sr, 60, 1, gt_hr).is_empty(),
            "long sustained tone must not emit early-GateOff click seeds"
        );
    }
