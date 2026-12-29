#[cfg(not(windows))]
#[test]
fn test_non_windows_cpu_fallback() {
    use super::*;
    assert!(global_cuda_engine().is_none());
    assert!(cuda_batch_threshold() >= 1);
}

#[test]
fn test_parse_cuda_batch_threshold() {
    use super::parse_cuda_batch_threshold;
    assert_eq!(parse_cuda_batch_threshold(None), 384);
    assert_eq!(parse_cuda_batch_threshold(Some("")), 384);
    assert_eq!(parse_cuda_batch_threshold(Some("0")), 384);
    assert_eq!(parse_cuda_batch_threshold(Some("not_a_number")), 384);
    assert_eq!(parse_cuda_batch_threshold(Some(" 128 ")), 128);
}

#[cfg(windows)]
mod win_tests {
    use super::super::*;
    use crate::sid_model::{
        apply_filter_keytrack, gt2_note_to_freq_word, FastGt2SidRenderer, FilterSpec, SidGenome,
        PAL_FPS,
    };

fn max_abs_diff(a: &[f32], b: &[f32]) -> f32 {
    assert_eq!(a.len(), b.len(), "length mismatch: {} vs {}", a.len(), b.len());
    a.iter()
        .zip(b.iter())
        .map(|(&x, &y)| (x - y).abs())
        .fold(0.0f32, f32::max)
}

fn build_static_filter_frames(
    fs: Option<&FilterSpec>,
    is_6581: bool,
    n_frames: usize,
    midi_pitch: i32,
) -> (Vec<u8>, Vec<u8>, Vec<u8>, bool) {
    let Some(f) = fs else {
        return (
            vec![0xFF; n_frames],
            vec![0; n_frames],
            vec![0x90; n_frames],
            false,
        );
    };
    if f.filt_enabled == 0 {
        return (
            vec![0xFF; n_frames],
            vec![0; n_frames],
            vec![0x90; n_frames],
            false,
        );
    }
    let voice_filtered = (f.filt_voice_mask & 0x01) != 0;
    if !voice_filtered {
        return (
            vec![0xFF; n_frames],
            vec![0; n_frames],
            vec![0x90; n_frames],
            false,
        );
    }
    let mut f_mode = f.filt_mode & 0xF0;
    if (f_mode & 0x70) == 0 {
        f_mode = 0x90;
    } else {
        f_mode |= 0x80;
    }
    f_mode |= f.filt_voice_mask & 0x0F;
    let f_res = f.filt_res & 0x0F;
    let cut_floor = if is_6581 { 0x34 } else { 0x04 };
    let f_cut = apply_filter_keytrack(
        f.filt_cutoff.clamp(cut_floor, 0xFF),
        midi_pitch,
        f.filt_res,
        is_6581,
    )
    .clamp(cut_floor, 0xFF);
    (
        vec![f_cut; n_frames],
        vec![f_res; n_frames],
        vec![f_mode; n_frames],
        true,
    )
}

struct SimpleJobSpec<'a> {
    wave: u8,
    firstwave: u8,
    ad: u8,
    sr_adsr: u8,
    pw: u16,
    midi_pitch: i32,
    gate_sec: f64,
    ring_mod_ratio: f32,
    filter: Option<&'a FilterSpec>,
    is_6581: bool,
    trim_test_f0: bool,
}

fn build_simple_genome_and_job(spec: SimpleJobSpec<'_>) -> (SidGenome, GpuNoteJob, usize) {
    let SimpleJobSpec {
        wave,
        firstwave,
        ad,
        sr_adsr,
        pw,
        midi_pitch,
        gate_sec,
        ring_mod_ratio,
        filter,
        is_6581,
        trim_test_f0,
    } = spec;
    let mut g = SidGenome {
        ad,
        sr: sr_adsr,
        gatetimer: 0x02,
        firstwave,
        role_ch: 0,
        has_vib: 0,
        vibdelay: 0,
        wt_len: 1,
        wt_loop: -1,
        pt_init: pw & 0x0FFF,
        pt_att_ticks: 0,
        pt_att_delta: 0,
        pt_lfo_ticks: 0,
        pt_lfo_speed: 0,
        ring_mod_ratio,
        ..SidGenome::default()
    };
    g.wt_wave[0] = wave;
    g.wt_note[0] = 0x00;

    let total_sec = gate_sec + 0.45;
    let n_frames = ((total_sec * PAL_FPS).round() as usize).max(6);
    let gt_val = (g.gatetimer & 0x3F) as usize;
    let has_test_f0 = firstwave < 0xFE && (firstwave & 0x08) != 0;
    let raw_gate_frames = ((gate_sec * PAL_FPS).round() as usize).max(3);
    let eff_gate_frames = raw_gate_frames.saturating_sub(gt_val).max(2);
    let gate_frames = eff_gate_frames + if trim_test_f0 && has_test_f0 { 1 } else { 0 };

    let c_note = (midi_pitch - 12).clamp(0, 95);
    let freq_word = gt2_note_to_freq_word(c_note);

    let mut frame_ctrl = vec![0u8; n_frames];
    let frame_freq = vec![freq_word; n_frames];
    let frame_pw = vec![g.pt_init; n_frames];
    let frame_ad = vec![ad; n_frames];
    let frame_sr = vec![sr_adsr; n_frames];

    for (f, ctrl) in frame_ctrl.iter_mut().enumerate() {
        let gate_mask = if f >= gate_frames { 0xFEu8 } else { 0xFFu8 };
        if f == 0 && firstwave < 0xFE && firstwave > 0 {
            *ctrl = firstwave & gate_mask;
        } else {
            *ctrl = wave & gate_mask;
        }
    }

    let (frame_cut, frame_res, frame_fmode, voice_is_filtered) =
        build_static_filter_frames(filter, is_6581, n_frames, midi_pitch);

    let job = GpuNoteJob {
        frame_ctrl,
        frame_freq,
        frame_pw,
        frame_ad,
        frame_sr,
        frame_cut,
        frame_res,
        frame_fmode,
        voice_is_filtered,
        trim_test_f0: trim_test_f0 && has_test_f0,
        ring_mod_ratio,
        mod_ratio_end: 0.0,
        mod_sweep_ticks: 0,
    };
    (g, job, n_frames)
}

#[test]
fn test_global_cuda_engine_detects_gpu() {
    let Some(eng) = require_cuda_engine_or_skip("test_global_cuda_engine_detects_gpu") else {
        return;
    };
    assert!(eng.sm_major() >= 7, "SM major {} < 7", eng.sm_major());
    assert!(!eng.device_name().is_empty());
    assert!(cuda_batch_threshold() >= 1);
    eprintln!(
        "CUDA engine ready: {} (SM {}.{}, {} SMs)",
        eng.device_name(),
        eng.sm_major(),
        eng.sm_minor(),
        eng.multiprocessor_count()
    );
}

#[test]
fn test_render_fused_batch_parity_8580_6581_sync_ringmod_aa() {
    let Some(eng) = require_cuda_engine_or_skip("test_render_fused_batch_parity_8580_6581_sync_ringmod_aa") else {
        return;
    };
    let gate_sec = 0.75;
    let sample_rate = 48_000u32;

    // 1. 8580 batch @ 48kHz 4x AA: Pulse unfiltered, Saw LP filtered, Sync+Ringmod BP+LP, Test-bit trim_f0
    let f_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x58,
        filt_res: 6,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let f_bp_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xB0,
        filt_cutoff: 0x70,
        filt_res: 10,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };

    let f_lp_low = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x04,
        filt_res: 12,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };

    let cases_8580 = [
        ("8580 Pulse unfiltered", 0x41u8, 0xFFu8, 0x09u8, 0x88u8, 0x0580u16, 60, 1.498f32, None, false),
        ("8580 Saw LP", 0x21, 0xFF, 0x18, 0xA6, 0x0800, 55, 1.498, Some(f_lp), false),
        ("8580 Sync+Ringmod BP+LP", 0x57, 0xFF, 0x0A, 0x48, 0x0480, 64, 1.498, Some(f_bp_lp), false),
        ("8580 Test-bit trim_f0", 0x61, 0x09, 0x18, 0xA6, 0x0600, 62, 1.498, Some(f_lp), true),
        ("8580 Pulse+Sync 0x43", 0x43, 0xFF, 0x08, 0x80, 0x0800, 58, 1.498, None, false),
        ("8580 Pulse+RM 0x45", 0x45, 0xFF, 0x08, 0x80, 0x0400, 60, 1.75, None, false),
        ("8580 Pulse+Sync+RM 0x47", 0x47, 0xFF, 0x08, 0x80, 0x0600, 62, 1.498, None, false),
        ("8580 Noise+Sync 0x83", 0x83, 0xFF, 0x20, 0x40, 0x0800, 60, 1.498, None, false),
        ("8580 Saw+Sync 0x23", 0x23, 0xFF, 0x08, 0x80, 0x0500, 56, 1.498, None, false),
        ("8580 Saw+Pulse+RM 0x65", 0x65, 0xFF, 0x08, 0x80, 0x0600, 60, 1.50, None, false),
        ("8580 Extreme PW low 0x0040", 0x41, 0xFF, 0x09, 0x88, 0x0040, 60, 1.498, None, false),
        ("8580 Extreme PW high 0x0FC0", 0x41, 0xFF, 0x09, 0x88, 0x0FC0, 60, 1.498, None, false),
        ("8580 Extreme Cutoff 0x04", 0x41, 0xFF, 0x09, 0x88, 0x0580, 60, 1.498, Some(f_lp_low), false),
    ];

    let cpu_8580 = FastGt2SidRenderer::new(sample_rate, false, 1);
    let spf = cpu_8580.samples_per_frame;
    let mut jobs_8580 = Vec::new();
    let mut cpu_wavs_8580 = Vec::new();
    let mut n_frames_common = 0usize;

    for &(_label, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_8580 {
        let (g, job, nf) = build_simple_genome_and_job(SimpleJobSpec {
            wave,
            firstwave: fw,
            ad,
            sr_adsr: sr_a,
            pw,
            midi_pitch: pitch,
            gate_sec,
            ring_mod_ratio: rm,
            filter: filt.as_ref(),
            is_6581: false,
            trim_test_f0: trim_f0,
        });
        n_frames_common = nf;
        let (cpu_w, _) = cpu_8580.synthesize_genome_ex(
            &g,
            crate::sid_model::SynthNoteParams::new(pitch, gate_sec, 1.0, 1),
            filt.as_ref(),
            trim_f0,
            true,);
        jobs_8580.push(job);
        cpu_wavs_8580.push(cpu_w);
    }

    let n_out = n_frames_common * spf;
    let (gpu_wavs_8580, _, _) = eng
        .render_fused_batch(
            &jobs_8580,
            FusedBatchConfig {
                sample_rate,
                is_6581: false,
                aa_decimation: true,
                n_frames: n_frames_common,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )
        .expect("CUDA 8580 fused batch failed");

    for (i, (label, ..)) in cases_8580.iter().enumerate() {
        let err = max_abs_diff(&gpu_wavs_8580[i], &cpu_wavs_8580[i]);
        assert!(
            err <= 2e-5,
            "8580 parity mismatch for {label}: max_abs_err = {err:.3e} (> 2e-5)"
        );
    }

    // 2. 6581 batch @ 48kHz 4x AA: High-Q LP + Sync+Ringmod HP + Unfiltered Saw
    let f_6581_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x78,
        filt_res: 12,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let f_6581_hp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xC0,
        filt_cutoff: 0x70,
        filt_res: 8,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let cases_6581 = [
        ("6581 Pulse High-Q LP", 0x41u8, 0xFFu8, 0x07u8, 0x96u8, 0x0400u16, 58, 1.498f32, Some(f_6581_lp), false),
        ("6581 Sync+Ringmod HP", 0x17, 0xFF, 0x09, 0x88, 0x0580, 65, 2.01, Some(f_6581_hp), false),
        ("6581 Saw unfiltered", 0x21, 0xFF, 0x09, 0x88, 0x0580, 60, 1.498, None, false),
    ];

    let cpu_6581 = FastGt2SidRenderer::new(sample_rate, true, 1);
    let mut jobs_6581 = Vec::new();
    let mut cpu_wavs_6581 = Vec::new();

    for &(_label, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_6581 {
        let (g, job, nf) = build_simple_genome_and_job(SimpleJobSpec {
            wave,
            firstwave: fw,
            ad,
            sr_adsr: sr_a,
            pw,
            midi_pitch: pitch,
            gate_sec,
            ring_mod_ratio: rm,
            filter: filt.as_ref(),
            is_6581: true,
            trim_test_f0: trim_f0,
        });
        assert_eq!(nf, n_frames_common);
        let (cpu_w, _) = cpu_6581.synthesize_genome_ex(
            &g,
            crate::sid_model::SynthNoteParams::new(pitch, gate_sec, 1.0, 1),
            filt.as_ref(),
            trim_f0,
            true,);
        jobs_6581.push(job);
        cpu_wavs_6581.push(cpu_w);
    }

    let (gpu_wavs_6581, _, _) = eng
        .render_fused_batch(
            &jobs_6581,
            FusedBatchConfig {
                sample_rate,
                is_6581: true,
                aa_decimation: true,
                n_frames: n_frames_common,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )
        .expect("CUDA 6581 fused batch failed");

    for (i, (label, ..)) in cases_6581.iter().enumerate() {
        let err = max_abs_diff(&gpu_wavs_6581[i], &cpu_wavs_6581[i]);
        assert!(
            err <= 2e-5,
            "6581 parity mismatch for {label}: max_abs_err = {err:.3e} (> 2e-5)"
        );
    }

    // 3. Non-AA mode (22050 Hz, aa_decimation = false)
    let cpu_22k = FastGt2SidRenderer::new(22_050, false, 1);
    let n_out_22k = n_frames_common * cpu_22k.samples_per_frame;
    let (g_22k, job_22k, _) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x57,
        firstwave: 0xFF,
        ad: 0x0A,
        sr_adsr: 0x48,
        pw: 0x0480,
        midi_pitch: 60,
        gate_sec,
        ring_mod_ratio: 1.498,
        filter: Some(&f_bp_lp),
        is_6581: false,
        trim_test_f0: false,
    });
    let (cpu_w_22k, _) = cpu_22k.synthesize_genome_ex(
        &g_22k,
        crate::sid_model::SynthNoteParams::new(60, gate_sec, 1.0, 1),
        Some(&f_bp_lp),
        false,
        false,);
    let (gpu_w_22k, _, _) = eng
        .render_fused_batch(
            &[job_22k],
            FusedBatchConfig {
                sample_rate: 22_050,
                is_6581: false,
                aa_decimation: false,
                n_frames: n_frames_common,
                samples_per_frame: cpu_22k.samples_per_frame,
                n_out_samples: n_out_22k,
                peak_norm: true,
            },
        )
        .expect("CUDA 22kHz no-AA batch failed");
    let err_22k = max_abs_diff(&gpu_w_22k[0], &cpu_w_22k);
    assert!(
        err_22k <= 2e-5,
        "22050Hz no-AA parity mismatch: max_abs_err = {err_22k:.3e}"
    );
}

#[test]
fn test_render_multistage_pt_ft_parity_cpu_gpu() {
    let Some(eng) = require_cuda_engine_or_skip("test_render_multistage_pt_ft_parity_cpu_gpu") else {
        return;
    };
    let sample_rate = 48_000u32;
    let renderer = FastGt2SidRenderer::new(sample_rate, false, 1);

    let mut g = SidGenome {
        wt_len: 1,
        ..SidGenome::default()
    };
    g.wt_wave[0] = 0x41;
    g.firstwave = 0xFF;
    g.pt_len = 4;
    g.pt_loop = -1;
    // [0x88, 0x00] -> hard jump after 4 ticks -> [0x82, 0x00] -> sweep
    g.pt_l[0] = 0x88; g.pt_r[0] = 0x00;
    g.pt_l[1] = 4;    g.pt_r[1] = 0x10;
    g.pt_l[2] = 0x82; g.pt_r[2] = 0x00;
    g.pt_l[3] = 6;    g.pt_r[3] = (-12i8) as u8;

    let mut fs = FilterSpec {
        filt_enabled: 1,
        ft_len: 5,
        ft_loop: -1,
        ..FilterSpec::default()
    };
    // LP(res=4) cutoff 0x90 -> sweep down 5 ticks -> switch to BP(res=12) cutoff 0x30
    fs.ft_l[0] = 0x90; fs.ft_r[0] = 0x41;
    fs.ft_l[1] = 0x00; fs.ft_r[1] = 0x90;
    fs.ft_l[2] = 5;    fs.ft_r[2] = (-8i8) as u8;
    fs.ft_l[3] = 0xA0; fs.ft_r[3] = 0xC1;
    fs.ft_l[4] = 0x00; fs.ft_r[4] = 0x30;

    let gate_sec = 0.40;
    let vf = renderer.build_voice_frames(&g, 60, gate_sec, 1.0, 1, false, None, 0.0);
    let (f_cut, f_res, f_mode) = renderer.compute_filter_frames_raw(Some(&fs), vf.n_frames, 60);
    let n_frames = vf.n_frames;
    let job = GpuNoteJob {
        frame_ctrl: vf.frame_ctrl,
        frame_freq: vf.frame_freq,
        frame_pw: vf.frame_pw,
        frame_ad: vf.frame_ad,
        frame_sr: vf.frame_sr,
        frame_cut: f_cut,
        frame_res: f_res,
        frame_fmode: f_mode,
        voice_is_filtered: true,
        trim_test_f0: false,
        ring_mod_ratio: g.ring_mod_ratio,
        mod_ratio_end: g.mod_ratio_end,
        mod_sweep_ticks: g.mod_sweep_ticks,
    };
    let (cpu_wav, _) = renderer.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(60, gate_sec, 1.0, 1), Some(&fs), false, true);
    let n_out = n_frames * renderer.samples_per_frame;
    let (gpu_wavs, _, _) = eng
        .render_fused_batch(
            &[job],
            FusedBatchConfig {
                sample_rate,
                is_6581: false,
                aa_decimation: true,
                n_frames,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )
        .unwrap();
    let diff = max_abs_diff(&cpu_wav, &gpu_wavs[0]);
    assert!(diff < 2e-4, "Multi-stage PT/FT GPU/CPU parity diff={diff}");
}

#[test]
fn test_apply_filter_grid_batch_parity_64_specs() {
    let Some(eng) = require_cuda_engine_or_skip("test_apply_filter_grid_batch_parity_64_specs") else {
        return;
    };
    let sample_rate = 48_000u32;
    let renderer = FastGt2SidRenderer::new(sample_rate, false, 1);

    let mut genome = SidGenome {
        wt_len: 1,
        ..SidGenome::default()
    };
    genome.wt_wave[0] = 0x57;
    genome.ring_mod_ratio = 1.498;
    genome.pt_init = 0x0480;
    genome.ad = 0x0A;
    genome.sr = 0x68;

    let (dry_wav, n_frames, _has_t0, _env_peak) =
        renderer.synthesize_prefilter_dry_ex(&genome, crate::sid_model::SynthNoteParams::new(60, 0.70, 1.0, 1), false, true);
    let n_out_samples = dry_wav.len() / 4;

    let mut specs: Vec<FilterSpec> = Vec::with_capacity(64);
    let modes = [0x90u8, 0xA0, 0xB0, 0xC0];
    for i in 0..64 {
        if i == 63 {
            specs.push(FilterSpec {
                filt_enabled: 0,
                ..FilterSpec::default()
            });
        } else {
            specs.push(FilterSpec {
                filt_enabled: 1,
                filt_mode: modes[i % modes.len()],
                filt_cutoff: (0x18 + (i / 4) * 12).min(0xE8) as u8,
                filt_res: ((i * 3) % 15) as u8,
                filt_voice_mask: 0x01,
                ..FilterSpec::default()
            });
        }
    }

    type FilterFramesTuple = (Vec<u8>, Vec<u8>, Vec<u8>, bool);
    let filter_frames: Vec<FilterFramesTuple> = specs
        .iter()
        .map(|fs| build_static_filter_frames(Some(fs), false, n_frames, 60))
        .collect();

    let (gpu_outs, _) = eng
        .apply_filter_grid_batch(
            &dry_wav,
            &filter_frames,
            false,
            FusedBatchConfig {
                sample_rate,
                is_6581: false,
                aa_decimation: true,
                n_frames,
                samples_per_frame: renderer.samples_per_frame,
                n_out_samples,
                peak_norm: true,
            },
        )
        .expect("CUDA apply_filter_grid_batch failed");
    assert_eq!(gpu_outs.len(), 64);

    let mut worst_err = 0.0f32;
    for (i, fs) in specs.iter().enumerate() {
        let cpu_out = renderer.apply_filter_to_dry_ex(
            &dry_wav,
            n_frames,
            false,
            Some(fs),
            0,
            false,
            true,
            60,
        );
        let err = max_abs_diff(&gpu_outs[i], &cpu_out);
        if err > worst_err {
            worst_err = err;
        }
        assert!(
            err <= 2e-5,
            "Filter grid spec #{i} parity mismatch: max_abs_err = {err:.3e} (> 2e-5)"
        );
    }
    eprintln!("64-spec 8580 filter grid parity PASS (worst max_abs_err = {worst_err:.2e})");

    // Also verify 6581 filter grid path (uses resid_fp_apply_filter_batch)
    let renderer_6581 = FastGt2SidRenderer::new(sample_rate, true, 1);
    let (dry_6581, nf_6581, _, _) =
        renderer_6581.synthesize_prefilter_dry_ex(&genome, crate::sid_model::SynthNoteParams::new(60, 0.55, 1.0, 1), false, true);
    let n_out_6581 = dry_6581.len() / 4;
    let specs_6581: Vec<FilterSpec> = (0..8)
        .map(|i| FilterSpec {
            filt_enabled: 1,
            filt_mode: modes[i % modes.len()],
            filt_cutoff: (0x38 + i * 0x16) as u8,
            filt_res: (i * 2).min(15) as u8,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        })
        .collect();
    type FilterFramesTuple6581 = (Vec<u8>, Vec<u8>, Vec<u8>, bool);
    let ff_6581: Vec<FilterFramesTuple6581> = specs_6581
        .iter()
        .map(|fs| build_static_filter_frames(Some(fs), true, nf_6581, 60))
        .collect();
    let (gpu_6581, _) = eng
        .apply_filter_grid_batch(
            &dry_6581,
            &ff_6581,
            false,
            FusedBatchConfig {
                sample_rate,
                is_6581: true,
                aa_decimation: true,
                n_frames: nf_6581,
                samples_per_frame: renderer_6581.samples_per_frame,
                n_out_samples: n_out_6581,
                peak_norm: true,
            },
        )
        .expect("CUDA 6581 apply_filter_grid_batch failed");
    for (i, fs) in specs_6581.iter().enumerate() {
        let cpu_out = renderer_6581.apply_filter_to_dry_ex(
            &dry_6581,
            nf_6581,
            false,
            Some(fs),
            0,
            false,
            true,
            60,
        );
        let err = max_abs_diff(&gpu_6581[i], &cpu_out);
        assert!(
            err <= 2e-5,
            "6581 filter grid spec #{i} parity mismatch: max_abs_err = {err:.3e}"
        );
    }
}

#[test]
fn test_multithreaded_cuda_context_safety() {
    let Some(eng_lease) = require_cuda_engine_or_skip("test_multithreaded_cuda_context_safety") else {
        return;
    };
    let eng = eng_lease.eng;
    let f_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x60,
        filt_res: 7,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let (g, job, nf) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x21,
        firstwave: 0xFF,
        ad: 0x09,
        sr_adsr: 0x88,
        pw: 0x0580,
        midi_pitch: 60,
        gate_sec: 0.40,
        ring_mod_ratio: 1.498,
        filter: Some(&f_lp),
        is_6581: false,
        trim_test_f0: false,
    });
    let cpu = FastGt2SidRenderer::new(48_000, false, 1);
    let n_out = nf * cpu.samples_per_frame;
    let (cpu_ref, _) = cpu.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(60, 0.40, 1.0, 1), Some(&f_lp), false, true);

    std::thread::scope(|s| {
        for _ in 0..4 {
            let job_c = job.clone();
            let cpu_c = &cpu_ref;
            s.spawn(move || {
                let (out, _, _) = eng
                    .render_fused_batch(
                        &[job_c],
                        FusedBatchConfig {
                            sample_rate: 48_000,
                            is_6581: false,
                            aa_decimation: true,
                            n_frames: nf,
                            samples_per_frame: default_samples_per_frame(48_000),
                            n_out_samples: n_out,
                            peak_norm: true,
                        },
                    )
                    .expect("Concurrent CUDA render failed");
                assert!(max_abs_diff(&out[0], cpu_c) <= 2e-5);
            });
        }
    });
}

fn pearson_corr(a: &[f32], b: &[f32]) -> f64 {
    let n = a.len().min(b.len()) as f64;
    if n < 2.0 {
        return 1.0;
    }
    let ma = a.iter().map(|&x| x as f64).sum::<f64>() / n;
    let mb = b.iter().map(|&x| x as f64).sum::<f64>() / n;
    let mut num = 0.0;
    let mut da2 = 0.0;
    let mut db2 = 0.0;
    for (&x, &y) in a.iter().zip(b.iter()) {
        let dx = x as f64 - ma;
        let dy = y as f64 - mb;
        num += dx * dy;
        da2 += dx * dx;
        db2 += dy * dy;
    }
    if da2 <= 1e-18 || db2 <= 1e-18 {
        return 1.0;
    }
    num / (da2.sqrt() * db2.sqrt())
}

#[test]
fn test_stage2b_gpu_features_and_loss_parity() {
    use crate::loss::{compute_audio_features, compute_audio_features_with_peak, compute_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_stage2b_gpu_features_and_loss_parity") else {
        return;
    };
    assert!(eng.has_gpu_feature_extraction(), "PTX must include resid_fp_extract_features_batch");

    let sr = 48_000u32;
    let gate_sec = 0.75;
    let f_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x58,
        filt_res: 7,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let f_bp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xB0,
        filt_cutoff: 0x70,
        filt_res: 11,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let cases_8580 = [
        ("8580 Pulse unfiltered", 0x41u8, 0xFFu8, 0x09u8, 0x88u8, 0x0580u16, 60, 1.498f32, None, false),
        ("8580 Saw LP", 0x21, 0xFF, 0x18, 0xA6, 0x0800, 55, 1.498, Some(f_lp), false),
        ("8580 Sync+Ringmod BP+LP", 0x57, 0xFF, 0x0A, 0x48, 0x0480, 64, 1.498, Some(f_bp), false),
        ("8580 Test-bit trim_f0", 0x61, 0x09, 0x18, 0xA6, 0x0600, 62, 1.498, Some(f_lp), true),
    ];

    let cpu_8580 = FastGt2SidRenderer::new(sr, false, 1);
    let spf = cpu_8580.samples_per_frame;
    let mut jobs = Vec::new();
    let mut genomes = Vec::new();
    let mut pitches = Vec::new();
    let mut gates = Vec::new();
    let mut cpu_feats = Vec::new();
    let mut nf_common = 0usize;

    for &(_lbl, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_8580 {
        let (g, job, nf) = build_simple_genome_and_job(SimpleJobSpec {
            wave,
            firstwave: fw,
            ad,
            sr_adsr: sr_a,
            pw,
            midi_pitch: pitch,
            gate_sec,
            ring_mod_ratio: rm,
            filter: filt.as_ref(),
            is_6581: false,
            trim_test_f0: trim_f0,
        });
        nf_common = nf;
        let (cpu_w, cpu_ep, cpu_rp) = cpu_8580.synthesize_genome_with_len_exact_ex_with_peak(
            &g, pitch, gate_sec, 1.0, 1, filt.as_ref(), trim_f0, true, None, None,
        );
        cpu_feats.push(compute_audio_features_with_peak(
            &cpu_w, sr, pitch, Some(gate_sec), cpu_ep, Some(cpu_rp), RESID_PATCH_FLAG_IS_REF,
        ));
        jobs.push(job);
        genomes.push(g);
        pitches.push(pitch);
        gates.push(Some(gate_sec));
    }

    let n_out = nf_common * spf;
    let gpu_feats = eng
        .render_fused_features_batch(
            &jobs,
            &pitches,
            &gates,
            None,
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf_common,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )
        .expect("render_fused_features_batch failed");

    let ref_f = cpu_feats[1].clone();
    for i in 0..cases_8580.len() {
        let cf = &cpu_feats[i];
        let gf = &gpu_feats[i];
        for (fname, cv, gv, tol) in [
            ("early_flatness", cf.early_flatness, gf.early_flatness, 1e-3f32),
            ("sust_flatness", cf.sust_flatness, gf.sust_flatness, 1e-3),
            ("early_crest", cf.early_crest, gf.early_crest, 1e-3),
            ("sust_crest", cf.sust_crest, gf.sust_crest, 1e-3),
            ("early_acf", cf.early_acf, gf.early_acf, 1e-3),
            ("sust_acf", cf.sust_acf, gf.sust_acf, 1e-3),
            ("max_interior_up_erb_jump", cf.max_interior_up_erb_jump, gf.max_interior_up_erb_jump, 1e-3),
            ("sub_rumble", cf.sub_rumble, gf.sub_rumble, 1e-4),
            ("interharm_ratio", cf.interharm_ratio, gf.interharm_ratio, 5e-4),
            ("tick_spec_flux", cf.tick_spec_flux, gf.tick_spec_flux, 1e-3),
        ] {
            assert!(
                (cv - gv).abs() <= tol,
                "Feature {fname} parity mismatch for {}: cpu={cv:.6}, gpu={gv:.6}",
                cases_8580[i].0
            );
        }
        let cl = compute_patch_loss(
            std::slice::from_ref(&ref_f),
            std::slice::from_ref(cf),
            &genomes[i],
            &[1.0],
            0.0,
        );
        let gl = compute_patch_loss(
            std::slice::from_ref(&ref_f),
            std::slice::from_ref(gf),
            &genomes[i],
            &[1.0],
            0.0,
        );
        let diff = (gl - cl).abs();
        eprintln!(
            "Stage2b parity {}: cpu_loss={:.6}, gpu_loss={:.6}, diff={:.2e}",
            cases_8580[i].0, cl, gl, diff
        );
        assert!(diff <= 0.005, "Loss parity mismatch for {}: |{gl} - {cl}| = {diff}", cases_8580[i].0);
    }

    // Short-note (0.18s) release-tail vibrato GPU parity check
    {
        let short_gate = 0.18f64;
        let mut g_vib = SidGenome {
            ad: 0x08,
            sr: 0x6A,
            firstwave: 0xFF,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_vib.wt_wave[0] = 0x21;
        g_vib.pt_init = 0x0800;
        g_vib.has_vib = 1;
        g_vib.vibdelay = 2;
        g_vib.vib_cmp = 6;
        g_vib.vib_shift = 2;
        let vf_v = cpu_8580.build_voice_frames(&g_vib, 64, short_gate, 1.0, 1, false, None, 0.0);
        let nf_v = vf_v.n_frames;
        let job_vib = GpuNoteJob {
            frame_ctrl: vf_v.frame_ctrl.clone(),
            frame_freq: vf_v.frame_freq.clone(),
            frame_pw: vf_v.frame_pw.clone(),
            frame_ad: vf_v.frame_ad.clone(),
            frame_sr: vf_v.frame_sr.clone(),
            frame_cut: vec![0xFF; nf_v],
            frame_res: vec![0; nf_v],
            frame_fmode: vec![0x90; nf_v],
            voice_is_filtered: false,
            trim_test_f0: false,
            ring_mod_ratio: g_vib.ring_mod_ratio,
            mod_ratio_end: g_vib.mod_ratio_end,
            mod_sweep_ticks: g_vib.mod_sweep_ticks,
        };
        let (cw_v, ep_v) = cpu_8580.synthesize_genome_ex(&g_vib, crate::sid_model::SynthNoteParams::new(64, short_gate, 1.0, 1), None, false, true);
        let cf_v = compute_audio_features(&cw_v, sr, 64, Some(short_gate), ep_v);
        let gf_v = eng
            .render_fused_features_batch(
                &[job_vib],
                &[64],
                &[Some(short_gate)],
                None,
                FusedBatchConfig {
                    sample_rate: sr,
                    is_6581: false,
                    aa_decimation: true,
                    n_frames: nf_v,
                    samples_per_frame: spf,
                    n_out_samples: nf_v * spf,
                    peak_norm: true,
                },
            )
            .expect("Short-note release vibrato GPU features failed");
        assert!(cf_v.sust_vib_cents > 2.0, "Expected release vibrato signal on short note, got {}", cf_v.sust_vib_cents);
        for (fname, cv, gv, tol) in [
            ("sust_vib_cents", cf_v.sust_vib_cents, gf_v[0].sust_vib_cents, 0.35f32),
            ("max_win_vib_cents", cf_v.max_win_vib_cents, gf_v[0].max_win_vib_cents, 0.35),
            ("late_vib_cents", cf_v.late_vib_cents, gf_v[0].late_vib_cents, 0.35),
            ("p95_pitch_dev_cents", cf_v.p95_pitch_dev_cents, gf_v[0].p95_pitch_dev_cents, 0.45),
            ("fast_vib_cents", cf_v.fast_vib_cents, gf_v[0].fast_vib_cents, 0.35),
            ("sub_rumble", cf_v.sub_rumble, gf_v[0].sub_rumble, 1e-4),
            ("early_flatness", cf_v.early_flatness, gf_v[0].early_flatness, 1e-3),
            ("sust_flatness", cf_v.sust_flatness, gf_v[0].sust_flatness, 1e-3),
        ] {
            assert!(
                (cv - gv).abs() <= tol,
                "Short-note release-vibrato {fname} parity mismatch: cpu={cv:.4}, gpu={gv:.4}"
            );
        }
    }

    // Regression test for early_pitch_dev_st frames 7..9 GPU/CPU parity
    {
        let pitch_gate = 0.50f64;
        let mut g_ep = SidGenome {
            ad: 0x08,
            sr: 0xAA,
            firstwave: 0xFF,
            wt_len: 11,
            wt_loop: 10,
            ..SidGenome::default()
        };
        for t in 0..11 {
            g_ep.wt_wave[t] = 0x21;
            g_ep.wt_note[t] = if (7..10).contains(&t) { 5 } else { 0 };
        }
        let vf_ep = cpu_8580.build_voice_frames(&g_ep, 64, pitch_gate, 1.0, 1, false, None, 0.0);
        let nf_ep = vf_ep.n_frames;
        let job_ep = GpuNoteJob {
            frame_ctrl: vf_ep.frame_ctrl.clone(),
            frame_freq: vf_ep.frame_freq.clone(),
            frame_pw: vf_ep.frame_pw.clone(),
            frame_ad: vf_ep.frame_ad.clone(),
            frame_sr: vf_ep.frame_sr.clone(),
            frame_cut: vec![0xFF; nf_ep],
            frame_res: vec![0; nf_ep],
            frame_fmode: vec![0x90; nf_ep],
            voice_is_filtered: false,
            trim_test_f0: false,
            ring_mod_ratio: g_ep.ring_mod_ratio,
            mod_ratio_end: g_ep.mod_ratio_end,
            mod_sweep_ticks: g_ep.mod_sweep_ticks,
        };
        let (cw_ep, ep_ep) = cpu_8580.synthesize_genome_ex(&g_ep, crate::sid_model::SynthNoteParams::new(64, pitch_gate, 1.0, 1), None, false, true);
        let cf_ep = compute_audio_features(&cw_ep, sr, 64, Some(pitch_gate), ep_ep);
        let gf_ep = eng
            .render_fused_features_batch(
                &[job_ep],
                &[64],
                &[Some(pitch_gate)],
                None,
                FusedBatchConfig {
                    sample_rate: sr,
                    is_6581: false,
                    aa_decimation: true,
                    n_frames: nf_ep,
                    samples_per_frame: spf,
                    n_out_samples: nf_ep * spf,
                    peak_norm: true,
                },
            )
            .expect("Early pitch deviation GPU features failed");
        assert!(
            cf_ep.early_pitch_dev_st >= 3.0,
            "Expected early_pitch_dev_st >= 3.0 on frames 7..9 pitch glitch, got {}",
            cf_ep.early_pitch_dev_st
        );
        assert!(
            (cf_ep.early_pitch_dev_st - gf_ep[0].early_pitch_dev_st).abs() <= 0.05,
            "early_pitch_dev_st frames 7..9 parity mismatch: cpu={:.4}, gpu={:.4}",
            cf_ep.early_pitch_dev_st,
            gf_ep[0].early_pitch_dev_st
        );
    }

    // Also verify 6581 & filter-grid 32-spec correlation + loss parity
    let (dry_w, nf_d, _, ep_d) = cpu_8580.synthesize_prefilter_dry_ex(&genomes[2], crate::sid_model::SynthNoteParams::new(64, gate_sec, 1.0, 1), false, true);
    let specs: Vec<FilterSpec> = (0..32)
        .map(|i| FilterSpec {
            filt_enabled: 1,
            filt_mode: [0x90u8, 0xA0, 0xB0, 0xC0][i % 4],
            filt_cutoff: (0x18 + (i / 2) * 12).min(0xE8) as u8,
            filt_res: (i % 15) as u8,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        })
        .collect();
    type FilterFramesTuple32 = (Vec<u8>, Vec<u8>, Vec<u8>, bool);
    let ff: Vec<FilterFramesTuple32> = specs
        .iter()
        .map(|fs| build_static_filter_frames(Some(fs), false, nf_d, 64))
        .collect();
    let gpu_gf = eng
        .apply_filter_grid_features_batch(
            &dry_w,
            &ff,
            SingleDryFilterMeta {
                midi_pitch: 64,
                gate_sec: Some(gate_sec),
                env_peak: ep_d,
                trim_test_f0: false,
            },
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf_d,
                samples_per_frame: spf,
                n_out_samples: dry_w.len() / 4,
                peak_norm: true,
            },
        )
        .expect("apply_filter_grid_features_batch failed");
    let mut grid_cpu = Vec::with_capacity(32);
    let mut grid_gpu = Vec::with_capacity(32);
    for (i, fs) in specs.iter().enumerate() {
        let (cw, c_rp) = cpu_8580.apply_filter_to_dry_ex_with_peak(&dry_w, nf_d, false, Some(fs), 0, false, true, 64, true);
        let cf = compute_audio_features_with_peak(&cw, sr, 64, Some(gate_sec), ep_d, Some(c_rp), RESID_PATCH_FLAG_IS_REF);
        let cl = compute_patch_loss(std::slice::from_ref(&cpu_feats[2]), &[cf], &genomes[2], &[1.0], 0.0);
        let gl = compute_patch_loss(std::slice::from_ref(&cpu_feats[2]), &[gpu_gf[i].clone()], &genomes[2], &[1.0], 0.0);
        assert!((gl - cl).abs() <= 0.005, "Filter grid loss diff at #{i}: gl={gl} vs cl={cl}");
        grid_cpu.push(cl);
        grid_gpu.push(gl);
    }
    let corr = pearson_corr(&grid_cpu, &grid_gpu);
    eprintln!("Stage2b 32-spec filter-grid loss corr={:.6}", corr);
    assert!(corr > 0.999, "Expected rank/pearson correlation > 0.999, got {corr}");

    // 6581 parity
    let cpu_6581 = FastGt2SidRenderer::new(sr, true, 1);
    let (g6, job6, nf6) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x41,
        firstwave: 0xFF,
        ad: 0x07,
        sr_adsr: 0x96,
        pw: 0x0400,
        midi_pitch: 58,
        gate_sec,
        ring_mod_ratio: 1.498,
        filter: Some(&f_lp),
        is_6581: true,
        trim_test_f0: false,
    });
    let (cw6, ep6, rp6) = cpu_6581.synthesize_genome_with_len_exact_ex_with_peak(
        &g6, 58, gate_sec, 1.0, 1, Some(&f_lp), false, true, None, None,
    );
    let cf6 = compute_audio_features_with_peak(&cw6, sr, 58, Some(gate_sec), ep6, Some(rp6), RESID_PATCH_FLAG_IS_REF);
    let gf6 = eng
        .render_fused_features_batch(
            &[job6],
            &[58],
            &[Some(gate_sec)],
            None,
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: true,
                aa_decimation: true,
                n_frames: nf6,
                samples_per_frame: cpu_6581.samples_per_frame,
                n_out_samples: nf6 * cpu_6581.samples_per_frame,
                peak_norm: true,
            },
        )
        .expect("6581 GPU features failed");
    let cl6 = compute_patch_loss(std::slice::from_ref(&ref_f), &[cf6], &g6, &[1.0], 0.0);
    let gl6 = compute_patch_loss(std::slice::from_ref(&ref_f), &[gf6[0].clone()], &g6, &[1.0], 0.0);
    assert!((gl6 - cl6).abs() <= 0.005, "6581 loss diff: gl={gl6} vs cl={cl6}");
}

#[test]
fn test_stage2b_filter_grid_multi_dry_parity_subset() {
    use crate::autotune::{build_preferred_filter_grid, NoteSample};
    use crate::loss::{compute_audio_features, compute_audio_features_with_peak, compute_patch_loss};
    use rayon::prelude::*;

    let Some(eng) = require_cuda_engine_or_skip("test_stage2b_filter_grid_multi_dry_parity_subset") else {
        return;
    };
    let sr = 48_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let full_grid = build_preferred_filter_grid();
    let grid: Vec<FilterSpec> = full_grid.into_iter().step_by(15).take(12).collect();
    let samples = [
        NoteSample { midi_pitch: 52, gate_sec: 0.70, velocity_dyn: 0.9 },
        NoteSample { midi_pitch: 67, gate_sec: 0.70, velocity_dyn: 0.85 },
    ];
    let mut bases = Vec::with_capacity(2);
    for &w in &[0x21u8, 0x57] {
        let mut g = SidGenome {
            wt_len: 1,
            ..SidGenome::default()
        };
        g.wt_wave[0] = w;
        g.ad = 0x09;
        g.sr = 0x88;
        bases.push(g);
    }

    let n_b = bases.len();
    let n_f = grid.len();
    let n_s = samples.len();
    let total_jobs = n_b * n_f * n_s;

    let ref_feats: Vec<AudioFeatures> = samples
        .iter()
        .map(|s| {
            let (w, ep) = renderer.synthesize_genome_ex(
                &bases[0], crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1), Some(&grid[1]), true, true,);
            compute_audio_features(&w, sr, s.midi_pitch, Some(s.gate_sec as f64), ep)
        })
        .collect();
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let mut jobs = Vec::with_capacity(total_jobs);
    let mut pitches = Vec::with_capacity(total_jobs);
    let mut gates = Vec::with_capacity(total_jobs);
    let mut nf_common = 0usize;
    for g in &bases {
        for fs in &grid {
            for s in &samples {
                let vf = renderer.build_voice_frames(
                    g, s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1, true, None, 0.0,
                );
                nf_common = vf.n_frames;
                let (cut, res, fmode) = if fs.filt_enabled != 0 {
                    renderer.compute_filter_frames_raw(Some(fs), vf.n_frames, s.midi_pitch)
                } else {
                    (vec![0xFF; vf.n_frames], vec![0; vf.n_frames], vec![0x90; vf.n_frames])
                };
                jobs.push(GpuNoteJob {
                    frame_ctrl: vf.frame_ctrl,
                    frame_freq: vf.frame_freq,
                    frame_pw: vf.frame_pw,
                    frame_ad: vf.frame_ad,
                    frame_sr: vf.frame_sr,
                    frame_cut: cut,
                    frame_res: res,
                    frame_fmode: fmode,
                    voice_is_filtered: fs.filt_enabled != 0 && (fs.filt_voice_mask & 1) != 0,
                    trim_test_f0: vf.has_test_f0,
                    ring_mod_ratio: g.ring_mod_ratio,
                    mod_ratio_end: g.mod_ratio_end,
                    mod_sweep_ticks: g.mod_sweep_ticks,
                });
                pitches.push(s.midi_pitch);
                gates.push(Some(s.gate_sec as f64));
            }
        }
    }
    let n_out = nf_common * renderer.samples_per_frame;

    let cfg_2b = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf_common,
        samples_per_frame: renderer.samples_per_frame,
        n_out_samples: n_out,
        peak_norm: true,
    };
    let feats_2b = eng.render_fused_features_batch(&jobs, &pitches, &gates, None, cfg_2b).unwrap();
    let losses_2b: Vec<f32> = (0..(n_b * n_f))
        .into_par_iter()
        .map(|p| {
            let b_idx = p / n_f;
            let base = p * n_s;
            compute_patch_loss(&ref_feats, &feats_2b[base..base + n_s], &bases[b_idx], &dyns, 0.0)
        })
        .collect();

    let dry_2b: Vec<(Vec<f32>, usize, bool, f32)> = (0..(n_b * n_s))
        .into_par_iter()
        .map(|idx| {
            let bi = idx / n_s;
            let si = idx % n_s;
            let s = &samples[si];
            renderer.synthesize_prefilter_dry_ex(
                &bases[bi], crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1), true, true,)
        })
        .collect();
    let dry_refs: Vec<&[f32]> = dry_2b.iter().map(|d| d.0.as_slice()).collect();
    let mut fg_frames = Vec::with_capacity(total_jobs);
    let mut fg_dry_idx = Vec::with_capacity(total_jobs);
    let mut fg_ep = Vec::with_capacity(total_jobs);
    let mut fg_trim = Vec::with_capacity(total_jobs);
    for bi in 0..n_b {
        for fs in &grid {
            for (si, samp) in samples.iter().enumerate() {
                let d_idx = bi * n_s + si;
                let is_filt = fs.filt_enabled != 0 && (fs.filt_voice_mask & 1) != 0;
                let frames = if is_filt {
                    let (cut, res, fmode) = renderer.compute_filter_frames_raw(Some(fs), nf_common, samp.midi_pitch);
                    (cut, res, fmode, true)
                } else {
                    (vec![0xFF; nf_common], vec![0; nf_common], vec![0x90; nf_common], false)
                };
                fg_frames.push(frames);
                fg_dry_idx.push(d_idx as i32);
                fg_ep.push(dry_2b[d_idx].3);
                fg_trim.push(dry_2b[d_idx].2);
            }
        }
    }
    let fg_inputs = MultiDryFilterInputs {
        dry_wavs: &dry_refs,
        dry_indices: &fg_dry_idx,
        env_peaks: &fg_ep,
        trim_f0_per_job: &fg_trim,
        midi_pitches: &pitches,
        gate_secs: &gates,
        filter_frames: &fg_frames,
    };
    let feats_fg = eng.apply_multi_dry_filter_grid_features_batch(&fg_inputs, None, cfg_2b).unwrap();
    let losses_fg: Vec<f32> = (0..(n_b * n_f))
        .into_par_iter()
        .map(|p| {
            let b_idx = p / n_f;
            let base = p * n_s;
            compute_patch_loss(&ref_feats, &feats_fg[base..base + n_s], &bases[b_idx], &dyns, 0.0)
        })
        .collect();

    let (wavs_2a, eps_2a, rps_2a) = eng.render_fused_batch(&jobs, cfg_2b).unwrap();
    let losses_2a: Vec<f32> = (0..(n_b * n_f))
        .into_par_iter()
        .map(|p| {
            let b_idx = p / n_f;
            let base = p * n_s;
            let cf: Vec<AudioFeatures> = (0..n_s)
                .map(|si| compute_audio_features_with_peak(
                    &wavs_2a[base + si], sr, samples[si].midi_pitch, Some(samples[si].gate_sec as f64),
                    eps_2a[base + si], Some(rps_2a[base + si]), RESID_PATCH_FLAG_IS_REF,
                ))
                .collect();
            compute_patch_loss(&ref_feats, &cf, &bases[b_idx], &dyns, 0.0)
        })
        .collect();

    let max_loss_diff = losses_2b.iter().zip(losses_2a.iter()).map(|(&a, &b)| (a - b).abs()).fold(0.0f32, f32::max);
    let max_fg_diff = losses_fg.iter().zip(losses_2a.iter()).map(|(&a, &b)| (a - b).abs()).fold(0.0f32, f32::max);
    let corr = pearson_corr(&losses_2a, &losses_2b);
    assert!(max_loss_diff <= 0.005, "Stage 2b vs 2a max diff {max_loss_diff}");
    assert!(max_fg_diff <= 0.005, "Stage 2b Multi-Dry FG vs 2a diff {max_fg_diff}");
    assert!(corr > 0.9999, "Stage 2b parity corr {corr} <= 0.9999");
}

#[test]
#[ignore = "CUDA throughput benchmark; run with -- --ignored --test-threads=1"]
fn bench_stage2b_2052_filter_grid_48khz_aa() {
    use crate::autotune::{build_preferred_filter_grid, NoteSample};
    use crate::loss::{compute_audio_features, compute_audio_features_with_peak, compute_patch_loss};
    use rayon::prelude::*;
    use std::time::Instant;

    let Some(eng) = require_cuda_engine_or_skip("test_stage2b_benchmark_1704_filter_grid_48khz_aa") else {
        return;
    };
    let sr = 48_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let grid = build_preferred_filter_grid(); // 142 filters
    let samples = [
        NoteSample { midi_pitch: 52, gate_sec: 0.70, velocity_dyn: 0.9 },
        NoteSample { midi_pitch: 60, gate_sec: 0.70, velocity_dyn: 1.0 },
        NoteSample { midi_pitch: 67, gate_sec: 0.70, velocity_dyn: 0.85 },
    ];
    let mut bases = Vec::with_capacity(4);
    for &w in &[0x11u8, 0x21, 0x41, 0x57] {
        let mut g = SidGenome {
            wt_len: 1,
            ..SidGenome::default()
        };
        g.wt_wave[0] = w;
        g.ad = 0x09;
        g.sr = 0x88;
        bases.push(g);
    }

    let n_b = bases.len();
    let n_f = grid.len();
    let n_s = samples.len();
    let total_jobs = n_b * n_f * n_s; // 4 * 171 * 3 = 2052
    assert_eq!(total_jobs, 2052);

    let ref_feats: Vec<AudioFeatures> = samples
        .iter()
        .map(|s| {
            let (w, ep) = renderer.synthesize_genome_ex(
                &bases[1], crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1), Some(&grid[10]), true, true,);
            compute_audio_features(&w, sr, s.midi_pitch, Some(s.gate_sec as f64), ep)
        })
        .collect();
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let mut jobs = Vec::with_capacity(total_jobs);
    let mut pitches = Vec::with_capacity(total_jobs);
    let mut gates = Vec::with_capacity(total_jobs);
    let mut nf_common = 0usize;
    for g in &bases {
        for fs in &grid {
            for s in &samples {
                let vf = renderer.build_voice_frames(
                    g, s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1, true, None, 0.0,
                );
                nf_common = vf.n_frames;
                let (cut, res, fmode) = if fs.filt_enabled != 0 {
                    renderer.compute_filter_frames_raw(Some(fs), vf.n_frames, s.midi_pitch)
                } else {
                    (vec![0xFF; vf.n_frames], vec![0; vf.n_frames], vec![0x90; vf.n_frames])
                };
                jobs.push(GpuNoteJob {
                    frame_ctrl: vf.frame_ctrl,
                    frame_freq: vf.frame_freq,
                    frame_pw: vf.frame_pw,
                    frame_ad: vf.frame_ad,
                    frame_sr: vf.frame_sr,
                    frame_cut: cut,
                    frame_res: res,
                    frame_fmode: fmode,
                    voice_is_filtered: fs.filt_enabled != 0 && (fs.filt_voice_mask & 1) != 0,
                    trim_test_f0: vf.has_test_f0,
                    ring_mod_ratio: g.ring_mod_ratio,
                    mod_ratio_end: g.mod_ratio_end,
                    mod_sweep_ticks: g.mod_sweep_ticks,
                });
                pitches.push(s.midi_pitch);
                gates.push(Some(s.gate_sec as f64));
            }
        }
    }
    let n_out = nf_common * renderer.samples_per_frame;

    let batch_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf_common,
        samples_per_frame: renderer.samples_per_frame,
        n_out_samples: n_out,
        peak_norm: true,
    };
    // Warmup GPU & mask cache
    let _ = eng.render_fused_features_batch(
        &jobs[..16], &pitches[..16], &gates[..16], None, batch_cfg,
    ).unwrap();

    // Stage 2b Fused benchmark (with sub-step breakdown)
    let t2b = Instant::now();
    let feats_2b = eng.render_fused_features_batch(
        &jobs, &pitches, &gates, None, batch_cfg,
    ).unwrap();
    let ms_2b_gpu = t2b.elapsed().as_secs_f64() * 1000.0;
    let t2b_loss = Instant::now();
    let losses_2b: Vec<f32> = (0..(n_b * n_f))
        .into_par_iter()
        .map(|p| {
            let b_idx = p / n_f;
            let base = p * n_s;
            compute_patch_loss(&ref_feats, &feats_2b[base..base + n_s], &bases[b_idx], &dyns, 0.0)
        })
        .collect();
    let ms_2b = t2b.elapsed().as_secs_f64() * 1000.0;
    let ms_2b_loss = t2b_loss.elapsed().as_secs_f64() * 1000.0;

    // Stage 2b Multi-Dry Batched Filter-Grid + GPU Features (12 drys -> 1,704 filter-grid fan-out in 1 batch)
    let t2b_fg = Instant::now();
    let dry_2b: Vec<(Vec<f32>, usize, bool, f32)> = (0..(n_b * n_s))
        .into_par_iter()
        .map(|idx| {
            let bi = idx / n_s;
            let si = idx % n_s;
            let s = &samples[si];
            renderer.synthesize_prefilter_dry_ex(
                &bases[bi], crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1), true, true,)
        })
        .collect();
    let ms_2b_fg_dry = t2b_fg.elapsed().as_secs_f64() * 1000.0;
    let dry_refs: Vec<&[f32]> = dry_2b.iter().map(|d| d.0.as_slice()).collect();
    let mut fg_frames = Vec::with_capacity(total_jobs);
    let mut fg_dry_idx = Vec::with_capacity(total_jobs);
    let mut fg_ep = Vec::with_capacity(total_jobs);
    let mut fg_trim = Vec::with_capacity(total_jobs);
    type CachedFilterFrames = (Vec<u8>, Vec<u8>, Vec<u8>, bool);
    let filter_frame_cache: Vec<CachedFilterFrames> = grid
        .iter()
        .map(|fs| {
            let is_filt = fs.filt_enabled != 0 && (fs.filt_voice_mask & 1) != 0;
            if is_filt {
                let (cut, res, fmode) = renderer.compute_filter_frames_raw(Some(fs), nf_common, 60);
                (cut, res, fmode, true)
            } else {
                (vec![0xFF; nf_common], vec![0; nf_common], vec![0x90; nf_common], false)
            }
        })
        .collect();
    for bi in 0..n_b {
        for cached_frames in filter_frame_cache.iter().take(n_f) {
            for si in 0..n_s {
                let d_idx = bi * n_s + si;
                fg_frames.push(cached_frames.clone());
                fg_dry_idx.push(d_idx as i32);
                fg_ep.push(dry_2b[d_idx].3);
                fg_trim.push(dry_2b[d_idx].2);
            }
        }
    }
    let feats_fg = eng.apply_multi_dry_filter_grid_features_batch(
        &MultiDryFilterInputs {
            dry_wavs: &dry_refs,
            dry_indices: &fg_dry_idx,
            env_peaks: &fg_ep,
            trim_f0_per_job: &fg_trim,
            midi_pitches: &pitches,
            gate_secs: &gates,
            filter_frames: &fg_frames,
        },
        None,
        batch_cfg,
    ).unwrap();
    let losses_fg: Vec<f32> = (0..(n_b * n_f))
        .into_par_iter()
        .map(|p| {
            let b_idx = p / n_f;
            let base = p * n_s;
            compute_patch_loss(&ref_feats, &feats_fg[base..base + n_s], &bases[b_idx], &dyns, 0.0)
        })
        .collect();
    let ms_2b_fg = t2b_fg.elapsed().as_secs_f64() * 1000.0;

    // Stage 2a benchmark (breakdown: GPU render+D2H vs CPU features+loss)
    let t2a = Instant::now();
    let (wavs_2a, eps_2a, rps_2a) = eng.render_fused_batch(
        &jobs, batch_cfg,
    ).unwrap();
    let ms_2a_gpu = t2a.elapsed().as_secs_f64() * 1000.0;
    let losses_2a: Vec<f32> = (0..(n_b * n_f))
        .into_par_iter()
        .map(|p| {
            let b_idx = p / n_f;
            let base = p * n_s;
            let cf: Vec<AudioFeatures> = (0..n_s)
                .map(|si| compute_audio_features_with_peak(
                    &wavs_2a[base + si], sr, samples[si].midi_pitch, Some(samples[si].gate_sec as f64),
                    eps_2a[base + si], Some(rps_2a[base + si]), RESID_PATCH_FLAG_IS_REF,
                ))
                .collect();
            compute_patch_loss(&ref_feats, &cf, &bases[b_idx], &dyns, 0.0)
        })
        .collect();
    let ms_2a = t2a.elapsed().as_secs_f64() * 1000.0;

    // CPU 32-thread benchmark (dry-cached filter grid)
    let t_cpu = Instant::now();
    type DryCacheItem = (Vec<f32>, usize, bool, f32);
    let dry_caches: Vec<Vec<DryCacheItem>> = bases
        .par_iter()
        .map(|g| {
            samples.iter().map(|s| renderer.synthesize_prefilter_dry_ex(g, crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1), true, true)).collect()
        })
        .collect();
    let losses_cpu: Vec<f32> = (0..(n_b * n_f))
        .into_par_iter()
        .map(|p| {
            let b_idx = p / n_f;
            let f_idx = p % n_f;
            let cf: Vec<AudioFeatures> = (0..n_s)
                .map(|si| {
                    let (ref dry, nf, ht0, ep) = dry_caches[b_idx][si];
                    let (w, rp) = renderer.apply_filter_to_dry_ex_with_peak(dry, nf, ht0, Some(&grid[f_idx]), 0, true, true, samples[si].midi_pitch, true);
                    compute_audio_features_with_peak(&w, sr, samples[si].midi_pitch, Some(samples[si].gate_sec as f64), ep, Some(rp), RESID_PATCH_FLAG_IS_REF)
                })
                .collect();
            compute_patch_loss(&ref_feats, &cf, &bases[b_idx], &dyns, 0.0)
        })
        .collect();
    let ms_cpu = t_cpu.elapsed().as_secs_f64() * 1000.0;

    let max_loss_diff = losses_2b.iter().zip(losses_2a.iter()).map(|(&a, &b)| (a - b).abs()).fold(0.0f32, f32::max);
    let max_rel_diff = losses_2b.iter().zip(losses_2a.iter()).map(|(&a, &b)| (a - b).abs() / a.max(b).max(1.0)).fold(0.0f32, f32::max);
    let max_fg_diff = losses_fg.iter().zip(losses_cpu.iter()).map(|(&a, &b)| (a - b).abs()).fold(0.0f32, f32::max);
    let max_fg_rel = losses_fg.iter().zip(losses_cpu.iter()).map(|(&a, &b)| (a - b).abs() / a.max(b).max(1.0)).fold(0.0f32, f32::max);
    let corr = pearson_corr(&losses_2a, &losses_2b);
    assert!(
        max_loss_diff <= 0.005 || max_rel_diff <= 1e-3,
        "1704-job Stage 2b vs 2a max diff {max_loss_diff} (rel {max_rel_diff:.2e})"
    );
    assert!(
        max_fg_diff <= 0.005 || max_fg_rel <= 1e-3,
        "1704-job Stage 2b Multi-Dry FG diff {max_fg_diff} (rel {max_fg_rel:.2e})"
    );
    assert!(corr > 0.9999, "1704-job corr {corr} <= 0.9999");

    eprintln!(
        "\n=== 1,704-Job Filter Grid (4x142x3 @ 48kHz 4xAA, {} samples/note) ===\n\
         Sub-timings: Stage2a_GPU={:.1}ms, Stage2a_CPU_feats={:.1}ms | Stage2b_Fused_GPU={:.1}ms, Stage2b_loss={:.1}ms | Stage2b_MultiDryFG_dry={:.1}ms\n\
         CPU 32-thread (dry-cached): {:.1} ms ({:.0} jobs/s)\n\
         CUDA Stage 2a (D2H wav + CPU feats): {:.1} ms ({:.0} jobs/s, {:.2}x vs CPU)\n\
         CUDA Stage 2b Fused (VRAM feats): {:.1} ms ({:.0} jobs/s, {:.2}x vs CPU, {:.2}x vs Stage 2a)\n\
         CUDA Stage 2b Multi-Dry Filter-Grid (VRAM feats): {:.1} ms ({:.0} jobs/s, {:.2}x vs CPU, {:.2}x vs Stage 2a)\n\
         Parity: max_loss_diff={:.2e}, max_fg_diff={:.2e}, pearson_r={:.6}, n_pairs={}",
        n_out,
        ms_2a_gpu, ms_2a - ms_2a_gpu, ms_2b_gpu, ms_2b_loss, ms_2b_fg_dry,
        ms_cpu, 1704.0 / (ms_cpu * 1e-3),
        ms_2a, 1704.0 / (ms_2a * 1e-3), ms_cpu / ms_2a,
        ms_2b, 1704.0 / (ms_2b * 1e-3), ms_cpu / ms_2b, ms_2a / ms_2b,
        ms_2b_fg, 1704.0 / (ms_2b_fg * 1e-3), ms_cpu / ms_2b_fg, ms_2a / ms_2b_fg,
        max_loss_diff, max_fg_diff, corr, losses_cpu.len()
    );
}

#[test]
fn test_microbatcher_multi_worker_gpu_throughput() {
    use std::sync::Barrier;
    use std::time::Instant;

    let Some(eng_lease) = require_cuda_engine_exclusive_or_skip("test_microbatcher_multi_worker_gpu_throughput") else {
        return;
    };
    let eng = eng_lease.eng;
    assert!(eng.has_gpu_feature_extraction());

    let sr = 48_000u32;
    let gate_sec = 0.70f64;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let pitches = [48i32, 55, 60, 67];

    let mut base_jobs = Vec::with_capacity(4);
    let mut nf_common = 0usize;
    for (idx, &p) in pitches.iter().enumerate() {
        let wave = [0x41u8, 0x21, 0x61, 0x51][idx];
        let (_, job, nf) = build_simple_genome_and_job(SimpleJobSpec {
            wave,
            firstwave: 0xFF,
            ad: 0x18,
            sr_adsr: 0xA6,
            pw: 0x0580,
            midi_pitch: p,
            gate_sec,
            ring_mod_ratio: 1.498,
            filter: None,
            is_6581: false,
            trim_test_f0: false,
        });
        nf_common = nf;
        base_jobs.push(job);
    }
    let n_out = nf_common * spf;
    let meta = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf_common,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };

    // Direct reference for the 4 templates
    let ref_feats = eng
        .render_fused_features_batch(
            &base_jobs,
            &pitches,
            &[Some(gate_sec); 4],
            None,
            meta,
        )
        .unwrap();

    let ref_rms: [f32; 4] = std::array::from_fn(|i| ref_feats[i].raw_rms);
    let (launches_before, jobs_before) = eng.microbatch_stats();
    let n_workers = 16usize;
    let iters_per_worker = 10usize;
    let jobs_per_iter = 32usize;
    let total_submitted = n_workers * iters_per_worker * jobs_per_iter;
    let barrier = std::sync::Arc::new(Barrier::new(n_workers));

    let t0 = Instant::now();
    let handles: Vec<_> = (0..n_workers)
        .map(|w_id| {
            let b = std::sync::Arc::clone(&barrier);
            let tmpls = base_jobs.clone();
            std::thread::spawn(move || {
                b.wait();
                let mut checked = 0usize;
                for iter_i in 0..iters_per_worker {
                    let mut batch_jobs = Vec::with_capacity(jobs_per_iter);
                    let mut batch_pitches = Vec::with_capacity(jobs_per_iter);
                    let mut batch_gates = Vec::with_capacity(jobs_per_iter);
                    for j in 0..jobs_per_iter {
                        let tpl_idx = (w_id + iter_i + j) & 3;
                        batch_jobs.push(tmpls[tpl_idx].clone());
                        batch_pitches.push(pitches[tpl_idx]);
                        batch_gates.push(Some(gate_sec));
                    }
                    let out = eng
                        .submit_fused_features_microbatch(
                            batch_jobs,
                            batch_pitches,
                            batch_gates,
                            None,
                            meta,
                        )
                        .unwrap();
                    assert_eq!(out.len(), jobs_per_iter);
                    if iter_i == 0 {
                        for (j, item) in out.iter().enumerate().take(jobs_per_iter) {
                            let tpl_idx = (w_id + iter_i + j) & 3;
                            let diff = (item.raw_rms - ref_rms[tpl_idx]).abs();
                            assert!(
                                diff < 1e-6,
                                "worker {w_id} slot {j} raw_rms diff {diff} >= 1e-6"
                            );
                        }
                    }
                    checked += out.len();
                }
                checked
            })
        })
        .collect();

    let mut total_checked = 0usize;
    for h in handles {
        total_checked += h.join().unwrap();
    }
    let elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
    let (launches_after, jobs_after) = eng.microbatch_stats();
    let launches = launches_after.saturating_sub(launches_before).max(1);
    let coalesced_jobs = jobs_after.saturating_sub(jobs_before);
    let avg_batch = coalesced_jobs as f64 / launches as f64;
    let notes_per_sec = total_submitted as f64 / (elapsed_ms * 1e-3);

    assert_eq!(total_checked, total_submitted);
    assert!(eng.has_concurrent_callers(), "16 workers must trigger concurrency detection");
    assert!(
        avg_batch > 64.0,
        "Expected 16 workers x 32 jobs to coalesce (avg_batch={avg_batch:.1} <= 64.0)"
    );

    eprintln!(
        "\n=== Stage 2c Micro-Batcher (16 workers x 10 x 32 = {} notes @ 48kHz 4xAA) ===\n\
         Wall time: {:.1} ms ({:.0} notes/sec) | GPU launches: {} | Avg batch size: {:.1} notes",
        total_submitted, elapsed_ms, notes_per_sec, launches, avg_batch
    );
}

#[test]
fn test_phase2_gpu_native_loss_parity() {
    use crate::loss::{compute_audio_features, compute_patch_loss_ms, eval_fine_am_ring_penalty};
    let Some(eng_lease) = require_cuda_engine_exclusive_or_skip("test_phase2_gpu_native_loss_parity") else {
        return;
    };
    let eng = eng_lease.eng;
    assert!(eng.has_gpu_loss_eval(), "PTX must expose resid_fp_eval_loss_batch");

    let sr = 44100u32;
    let gate_sec = 0.55;
    let f_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x58,
        filt_res: 8,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let f_bp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xB0,
        filt_cutoff: 0x70,
        filt_res: 11,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };

    let pitches_multi = [48i32, 60, 67];
    let dyns = [0.85f32, 1.0, 0.9];
    let cpu_8580 = FastGt2SidRenderer::new(sr, false, 1);
    let spf = cpu_8580.samples_per_frame;

    // Reference features for 3 pitches (cached once in VRAM via RefFeaturesHandle)
    let mut ref_g = SidGenome {
        wt_len: 1,
        ..SidGenome::default()
    };
    ref_g.wt_wave[0] = 0x21;
    ref_g.ad = 0x18;
    ref_g.sr = 0xA6;
    ref_g.pt_init = 0x0800;
    let ref_feats: Vec<AudioFeatures> = pitches_multi
        .iter()
        .map(|&p| {
            let (w, ep) = cpu_8580.synthesize_genome_ex(
                &ref_g, crate::sid_model::SynthNoteParams::new(p, gate_sec, 1.0, 1), Some(&f_lp), false, true,);
            compute_audio_features(&w, sr, p, Some(gate_sec), ep)
        })
        .collect();
    let ref_h = eng.upload_ref_features(&ref_feats).unwrap();
    let ref_h2 = eng.upload_ref_features(&ref_feats).unwrap();
    assert_eq!(ref_h.d_ptr, ref_h2.d_ptr, "RefFeaturesHandle cache hit failed");
    let mut altered_feats = ref_feats.clone();
    altered_feats[0].raw_rms += 0.05;
    let ref_h3 = eng.upload_ref_features(&altered_feats).unwrap();
    assert_ne!(ref_h.d_ptr, ref_h3.d_ptr, "Distinct ref_feats must not alias cached RefFeaturesHandle");
    drop(ref_h3);

    let configs = [
        (0x41u8, 0xFFu8, 0x09u8, 0x88u8, 0x0580u16, 1.498f32, None, false, 0x02u8),
        (0x21, 0xFF, 0x18, 0xA6, 0x0800, 1.498, Some(f_lp), false, 0x40),
        (0x57, 0xFF, 0x0A, 0x48, 0x0480, 1.498, Some(f_bp), false, 0x04),
        (0x61, 0x09, 0x18, 0xA6, 0x0600, 1.498, Some(f_lp), true, 0x02),
        (0x11, 0xFF, 0x2A, 0x94, 0x0400, 1.498, None, false, 0x01),
    ];

    let mut genomes = Vec::with_capacity(configs.len());
    let mut jobs = Vec::with_capacity(configs.len() * pitches_multi.len());
    let mut job_pitches = Vec::with_capacity(configs.len() * pitches_multi.len());
    let mut job_gates = Vec::with_capacity(configs.len() * pitches_multi.len());
    let mut cpu_feats_all = Vec::with_capacity(configs.len() * pitches_multi.len());
    let mut nf_common = 0usize;

    for &(wave, fw, ad, sr_a, pw, rm, filt, trim_f0, gt) in &configs {
        let mut g_base = SidGenome::default();
        for (pi, &pitch) in pitches_multi.iter().enumerate() {
            let (mut g, _, _) = build_simple_genome_and_job(SimpleJobSpec {
                wave,
                firstwave: fw,
                ad,
                sr_adsr: sr_a,
                pw,
                midi_pitch: pitch,
                gate_sec,
                ring_mod_ratio: rm,
                filter: filt.as_ref(),
                is_6581: false,
                trim_test_f0: trim_f0,
            });
            g.gatetimer = gt;
            if pi == 0 {
                g_base = g;
            }
            let vf = cpu_8580.build_voice_frames(&g, pitch, gate_sec, 1.0, 1, trim_f0, None, 0.0);
            let (frame_cut, frame_res, frame_fmode) =
                cpu_8580.compute_filter_frames_raw(filt.as_ref(), vf.n_frames, pitch);
            let voice_is_filtered = filt
                .as_ref()
                .is_some_and(|f| f.filt_enabled != 0 && (f.filt_voice_mask & 0x01) != 0);
            let job = GpuNoteJob {
                frame_ctrl: vf.frame_ctrl,
                frame_freq: vf.frame_freq,
                frame_pw: vf.frame_pw,
                frame_ad: vf.frame_ad,
                frame_sr: vf.frame_sr,
                frame_cut,
                frame_res,
                frame_fmode,
                voice_is_filtered,
                trim_test_f0: trim_f0 && vf.has_test_f0,
                ring_mod_ratio: g.ring_mod_ratio,
                mod_ratio_end: g.mod_ratio_end,
                mod_sweep_ticks: g.mod_sweep_ticks,
            };
            nf_common = vf.n_frames;
            let (w, ep, rp) = cpu_8580.synthesize_genome_with_len_exact_ex_with_peak(
                &g, pitch, gate_sec, 1.0, 1, filt.as_ref(), trim_f0, true, None, None,
            );
            cpu_feats_all.push(crate::loss::compute_audio_features_with_peak(
                &w, sr, pitch, Some(gate_sec), ep, Some(rp), RESID_PATCH_FLAG_IS_REF,
            ));
            jobs.push(job);
            job_pitches.push(pitch);
            job_gates.push(Some(gate_sec));
        }
        genomes.push(g_base);
    }

    let n_out = nf_common * spf;
    let brightness = 0.25f32;
    let multispeed = 2u8;
    let batch_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf_common,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };

    for &inc_fine_am in &[false, true] {
        let gpu_losses = eng
            .render_fused_losses_batch(
                &jobs,
                &job_pitches,
                &job_gates,
                &MelodicLossInputs {
                    ref_handle: &ref_h,
                    genomes: &genomes,
                    sample_dyns: &dyns,
                    patch_flags: None,
                    loss_cfg: LossEvalConfig {
                        brightness,
                        multispeed,
                        include_fine_am: inc_fine_am,
                        fast_f1_loss: false,
                    },
                },
                batch_cfg,
            )
            .unwrap();
        assert_eq!(gpu_losses.len(), genomes.len());
        for (ci, g) in genomes.iter().enumerate() {
            let c_feats = &cpu_feats_all[ci * 3..ci * 3 + 3];
            let cpu_l = compute_patch_loss_ms(&ref_feats, c_feats, g, &dyns, brightness, multispeed)
                + if inc_fine_am {
                    eval_fine_am_ring_penalty(&ref_feats, c_feats)
                } else {
                    0.0
                };
            let diff = (gpu_losses[ci] - cpu_l).abs();
            assert!(
                diff < 1e-4,
                "Phase2 loss parity mismatch (cand {ci}, fine_am={inc_fine_am}): cpu={cpu_l:.6}, gpu={:.6}, diff={diff:.2e}",
                gpu_losses[ci]
            );
        }
    }

    // Verify micro-batched loss submission across 4 concurrent workers
    let meta = batch_cfg;
    let mb_handles: Vec<_> = (0..4usize)
        .map(|w| {
            let j_sub = jobs[..6].to_vec();
            let p_sub = job_pitches[..6].to_vec();
            let g_sub = job_gates[..6].to_vec();
            let gen_sub = genomes[..2].to_vec();
            let d_sub = dyns.to_vec();
            let rh = ref_h.clone();
            std::thread::spawn(move || {
                let out = eng
                    .submit_fused_losses_microbatch(
                        j_sub,
                        &rh,
                        gen_sub,
                        MicroBatchNotePayload {
                            midi_pitches: p_sub,
                            gate_secs: g_sub,
                            sample_dyns: d_sub,
                            patch_flags: None,
                        },
                        LossEvalConfig {
                            brightness,
                            multispeed,
                            include_fine_am: true,
                            fast_f1_loss: false,
                        },
                        meta,
                    )
                    .unwrap();
                assert_eq!(out.len(), 2);
                (w, out)
            })
        })
        .collect();
    let cpu_l0 = compute_patch_loss_ms(&ref_feats, &cpu_feats_all[0..3], &genomes[0], &dyns, brightness, multispeed)
        + eval_fine_am_ring_penalty(&ref_feats, &cpu_feats_all[0..3]);
    let cpu_l1 = compute_patch_loss_ms(&ref_feats, &cpu_feats_all[3..6], &genomes[1], &dyns, brightness, multispeed)
        + eval_fine_am_ring_penalty(&ref_feats, &cpu_feats_all[3..6]);
    for h in mb_handles {
        let (w, out) = h.join().unwrap();
        assert!((out[0] - cpu_l0).abs() < 1e-4, "worker {w} cand 0 diff");
        assert!((out[1] - cpu_l1).abs() < 1e-4, "worker {w} cand 1 diff");
    }
    eprintln!("Phase 2 GPU-native scalar loss parity PASS (< 1e-4, single + 3-pitch + fine_am + microbatch)");
}

#[test]
fn test_microbatcher_multi_ref_ptrs_heterogeneous_samples_parity() {
    use crate::loss::{compute_audio_features_with_peak, compute_patch_loss_ms, eval_fine_am_ring_penalty};
    let Some(eng_lease) = require_cuda_engine_exclusive_or_skip("test_microbatcher_multi_ref_ptrs_heterogeneous_samples_parity") else {
        return;
    };
    let eng = eng_lease.eng;
    assert!(eng.has_gpu_loss_eval(), "PTX must expose resid_fp_eval_loss_batch");

    // Verify dynamic_microbatch_chunk respects VRAM budget including fixed feat_scratch (64 KB/job)
    let feat_scratch_bytes = crate::cuda_backend::RESID_FEAT_SCRATCH_FLOATS * std::mem::size_of::<f32>();
    let c_48k_512m = crate::cuda_backend::microbatch::dynamic_microbatch_chunk(512 * 1024 * 1024, 59_396, true);
    let bytes_48k = c_48k_512m * (59_396 * 4 + feat_scratch_bytes);
    assert!(bytes_48k <= 512 * 1024 * 1024, "48kHz chunk exceeded 512MB budget: {c_48k_512m} jobs = {bytes_48k} B");
    let c_short_2g = crate::cuda_backend::microbatch::dynamic_microbatch_chunk(2 * 1024 * 1024 * 1024, 4_000, true);
    let feat_short = c_short_2g * feat_scratch_bytes;
    assert!(feat_short <= 2 * 1024 * 1024 * 1024, "short-note chunk feat_scratch exceeded 2GB budget: {c_short_2g} jobs = {feat_short} B");
    let c_wav_2g = crate::cuda_backend::microbatch::dynamic_microbatch_chunk(2 * 1024 * 1024 * 1024, 4_000, false);
    assert!(c_wav_2g >= c_short_2g);

    let sr = 24_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let gate_sec = 0.24f64;
    let min_total_sec = Some(gate_sec + 0.45);
    let brightness = 0.0f32;
    let multispeed = 1u8;

    // 3 distinct RefFeaturesHandles with heterogeneous n_samples (1, 3, 2)
    let ref_specs: Vec<(u8, u16, Vec<i32>, Vec<f32>)> = vec![
        (0x21, 0x0800, vec![60], vec![1.0]),
        (0x41, 0x0400, vec![48, 60, 72], vec![0.7, 1.0, 0.8]),
        (0x11, 0x0800, vec![55, 67], vec![0.9, 0.6]),
    ];
    let mut cand_genomes = Vec::new();
    for &(w, pw) in &[(0x21u8, 0x0800u16), (0x41u8, 0x0280u16)] {
        let mut g = SidGenome {
            ad: 0x16,
            sr: 0x94,
            wt_len: 1,
            ..SidGenome::default()
        };
        g.wt_wave[0] = w;
        g.pt_init = pw;
        cand_genomes.push(g);
    }

    let mut worker_data = Vec::new();
    let mut nf_common = 0usize;
    for &(rw, rpw, ref pitches, ref dyns) in &ref_specs {
        let mut rg = SidGenome {
            ad: 0x0C,
            sr: 0xA4,
            wt_len: 1,
            ..SidGenome::default()
        };
        rg.wt_wave[0] = rw;
        rg.pt_init = rpw;
        for &p in pitches {
            let vf = renderer.build_voice_frames(&rg, p, gate_sec, 1.0, 1, true, min_total_sec, 0.0);
            nf_common = nf_common.max(vf.n_frames);
        }
        worker_data.push((rg, pitches.clone(), dyns.clone()));
    }
    let n_out = nf_common * spf;
    let meta = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf_common,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };

    let mut prepared = Vec::new();
    for (rg, pitches, dyns) in worker_data {
        let mut ref_feats = Vec::new();
        for &p in &pitches {
            let (wr, epr, rpr) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
                &rg, p, gate_sec, 1.0, 1, None, true, true, min_total_sec, None,
            );
            ref_feats.push(compute_audio_features_with_peak(&wr, sr, p, Some(gate_sec), epr, Some(rpr), RESID_PATCH_FLAG_IS_REF));
        }
        let ref_h = eng.upload_ref_features(&ref_feats).expect("upload_ref_features failed");
        let mut jobs = Vec::new();
        let mut job_pitches = Vec::new();
        let mut job_gates = Vec::new();
        let mut expected = Vec::new();
        for cg in &cand_genomes {
            let mut c_feats = Vec::new();
            for &p in &pitches {
                let (wc, epc, rpc) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
                    cg, p, gate_sec, 1.0, 1, None, true, true, min_total_sec, None,
                );
                c_feats.push(compute_audio_features_with_peak(&wc, sr, p, Some(gate_sec), epc, Some(rpc), 0));
                let vf = renderer.build_voice_frames(cg, p, gate_sec, 1.0, 1, true, min_total_sec, 0.0);
                let nf = vf.n_frames;
                jobs.push(GpuNoteJob {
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
                    ring_mod_ratio: cg.ring_mod_ratio,
                    mod_ratio_end: cg.mod_ratio_end,
                    mod_sweep_ticks: cg.mod_sweep_ticks,
                });
                job_pitches.push(p);
                job_gates.push(Some(gate_sec));
            }
            let l = compute_patch_loss_ms(&ref_feats, &c_feats, cg, &dyns, brightness, multispeed)
                + eval_fine_am_ring_penalty(&ref_feats, &c_feats);
            expected.push(l);
        }
        prepared.push((ref_h, jobs, job_pitches, job_gates, dyns, expected));
    }

    // Verify all 3 RefFeaturesHandles are distinct device pointers
    assert_ne!(prepared[0].0.d_ptr, prepared[1].0.d_ptr);
    assert_ne!(prepared[1].0.d_ptr, prepared[2].0.d_ptr);
    assert_ne!(prepared[0].0.d_ptr, prepared[2].0.d_ptr);

    struct ActiveWorkersGuard(usize);
    impl Drop for ActiveWorkersGuard {
        fn drop(&mut self) {
            crate::cuda_backend::set_active_workers_hint(self.0);
        }
    }

    let _aw_guard = ActiveWorkersGuard(crate::cuda_backend::active_workers_hint());
    crate::cuda_backend::set_active_workers_hint(prepared.len());
    let prev_multi_ref = crate::cuda_backend::microbatch::MB_MULTI_REF_LAUNCHES
        .load(std::sync::atomic::Ordering::Relaxed);
    let barrier = std::sync::Arc::new(std::sync::Barrier::new(prepared.len()));
    let handles: Vec<_> = prepared
        .into_iter()
        .enumerate()
        .map(|(wi, (rh, jobs, jp, jg, dyns, expected))| {
            let gens = cand_genomes.clone();
            let bar = std::sync::Arc::clone(&barrier);
            std::thread::spawn(move || {
                bar.wait();
                let out = eng
                    .submit_fused_losses_microbatch(
                        jobs,
                        &rh,
                        gens,
                        MicroBatchNotePayload {
                            midi_pitches: jp,
                            gate_secs: jg,
                            sample_dyns: dyns,
                            patch_flags: None,
                        },
                        LossEvalConfig {
                            brightness,
                            multispeed,
                            include_fine_am: true,
                            fast_f1_loss: false,
                        },
                        meta,
                    )
                    .expect("multi-ref submit_fused_losses_microbatch failed");
                (wi, out, expected)
            })
        })
        .collect();
    let mut results = Vec::new();
    for h in handles {
        results.push(h.join().unwrap());
    }
    let multi_ref_delta = crate::cuda_backend::microbatch::MB_MULTI_REF_LAUNCHES
        .load(std::sync::atomic::Ordering::Relaxed)
        - prev_multi_ref;
    assert!(
        multi_ref_delta >= 1,
        "Expected multi-ref ref_ptrs kernel branch to execute for 3 distinct ref_handles, got multi_ref_delta={multi_ref_delta}"
    );
    for (wi, out, expected) in results {
        assert_eq!(out.len(), expected.len());
        for (ci, (&g, &e)) in out.iter().zip(expected.iter()).enumerate() {
            let diff = (g - e).abs();
            assert!(
                diff < 1e-4,
                "multi-ref worker {wi} cand {ci} parity mismatch: cpu={e:.6} gpu={g:.6} diff={diff:.2e}"
            );
        }
    }
    eprintln!("Multi-ref ref_ptrs heterogeneous-samples microbatch parity PASS (3 refs [1,3,2] -> 1 launch, < 1e-4)");
}

#[test]
fn test_phase2_shared_filter_parity() {
    use crate::loss::{compute_audio_features, compute_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_phase2_shared_filter_parity") else {
        return;
    };
    assert!(eng.has_shared_filter_gpu(), "PTX must expose resid_fp_shared_filter_batch");

    let sr = 48000u32;
    let gate_sec = 0.50;
    let f_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x62,
        filt_res: 10,
        filt_voice_mask: 0x05, // voice 1 & 3 filtered, voice 2 dry bypass!
        ..FilterSpec::default()
    };

    for &is_6581 in &[false, true] {
        let renderer = FastGt2SidRenderer::new(sr, is_6581, 1);
        let spf = renderer.samples_per_frame;
        let specs_3v = [
            (0x21u8, 0xFFu8, 0x09u8, 0x88u8, 0x0800u16, 60i32, 1.0f32),
            (0x41u8, 0xFFu8, 0x18u8, 0x99u8, 0x0500u16, 60i32, 1.0f32),
            (0x11u8, 0xFFu8, 0x0Bu8, 0xAAu8, 0x0800u16, 48i32, 1.0f32),
        ];
        let mut jobs = Vec::new();
        let mut genomes = Vec::new();
        let mut nf_common = 0usize;
        for &(wave, fw, ad, sr_a, pw, pitch, rm) in &specs_3v {
            let (g, _, _) = build_simple_genome_and_job(SimpleJobSpec {
                wave,
                firstwave: fw,
                ad,
                sr_adsr: sr_a,
                pw,
                midi_pitch: pitch,
                gate_sec,
                ring_mod_ratio: rm,
                filter: None,
                is_6581,
                trim_test_f0: false,
            });
            let vf = renderer.build_voice_frames(&g, pitch, gate_sec, 1.0, 1, false, None, 0.0);
            nf_common = vf.n_frames;
            let job = GpuNoteJob {
                frame_ctrl: vf.frame_ctrl,
                frame_freq: vf.frame_freq,
                frame_pw: vf.frame_pw,
                frame_ad: vf.frame_ad,
                frame_sr: vf.frame_sr,
                frame_cut: vec![0xFF; vf.n_frames],
                frame_res: vec![0; vf.n_frames],
                frame_fmode: vec![0x90; vf.n_frames],
                voice_is_filtered: false,
                trim_test_f0: vf.has_test_f0,
                ring_mod_ratio: g.ring_mod_ratio,
                mod_ratio_end: g.mod_ratio_end,
                mod_sweep_ticks: g.mod_sweep_ticks,
            };
            jobs.push(job);
            genomes.push(g);
        }
        let n_out = nf_common * spf;
        let batch_cfg = FusedBatchConfig {
            sample_rate: sr,
            is_6581,
            aa_decimation: true,
            n_frames: nf_common,
            samples_per_frame: spf,
            n_out_samples: n_out,
            peak_norm: false,
        };

        // Render dry voices directly into persistent VRAM
        let vram_dry = eng
            .render_dry_batch_to_vram(&jobs, batch_cfg)
            .unwrap();

        // CPU dry buffers for parity reference
        let mut cpu_drys: Vec<(Vec<f32>, f32)> = Vec::new();
        for (idx, &(_, _, _, _, _, pitch, _)) in specs_3v.iter().enumerate() {
            let (dw, _nf, _tf0, ep) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                &genomes[idx], pitch, gate_sec, 1.0, 1, false, 0.0, true, None,
            );
            cpu_drys.push((dw, ep));
        }
        let (f_cut, f_res, f_fmode) = renderer.compute_filter_frames_raw(Some(&f_lp), nf_common, 60);

        // Check both 2-voice (v3=None) and 3-voice (v3=Some) shared filter
        let cpu_wav_2v = renderer.apply_shared_single_sid_filter_ex(
            &[(&cpu_drys[0].0, 1.0), (&cpu_drys[1].0, 0.7)],
            nf_common,
            Some(&f_lp),
            f_lp.filt_voice_mask,
            true,
            60,
        );
        let cpu_wav_3v = renderer.apply_shared_single_sid_filter_ex(
            &[(&cpu_drys[0].0, 1.0), (&cpu_drys[1].0, 0.7), (&cpu_drys[2].0, 0.5)],
            nf_common,
            Some(&f_lp),
            f_lp.filt_voice_mask,
            true,
            60,
        );

        let ep_2v = vram_dry.env_peaks[0].max(vram_dry.env_peaks[1]);
        let ep_3v = ep_2v.max(vram_dry.env_peaks[2]);
        let s_jobs = vec![
            SharedFilterJob {
                idx1: 0,
                idx2: 1,
                idx3: None,
                gain1: 1.0,
                gain2: 0.7,
                gain3: 0.0,
                frame_cut: f_cut.clone(),
                frame_res: f_res.clone(),
                frame_fmode: f_fmode.clone(),
                voice_filt_mask: f_lp.filt_voice_mask,
                has_filter: true,
                trim_test_f0: false,
                midi_pitch: 60,
                gate_sec: Some(gate_sec),
                env_peak: ep_2v,
            },
            SharedFilterJob {
                idx1: 0,
                idx2: 1,
                idx3: Some(2),
                gain1: 1.0,
                gain2: 0.7,
                gain3: 0.5,
                frame_cut: f_cut,
                frame_res: f_res,
                frame_fmode: f_fmode,
                voice_filt_mask: f_lp.filt_voice_mask,
                has_filter: true,
                trim_test_f0: false,
                midi_pitch: 60,
                gate_sec: Some(gate_sec),
                env_peak: ep_3v,
            },
        ];

        let shared_in = SharedFilterInputs {
            dry_v1: &vram_dry,
            dry_v2: &vram_dry,
            dry_v3: Some(&vram_dry),
            shared_jobs: &s_jobs,
        };
        let gpu_wavs = eng
            .apply_shared_filter_batch(&shared_in, batch_cfg)
            .unwrap();

        let err_2v = max_abs_diff(&cpu_wav_2v, &gpu_wavs[0]);
        let err_3v = max_abs_diff(&cpu_wav_3v, &gpu_wavs[1]);
        assert!(err_2v <= 2e-5, "Shared filter 2V parity mismatch (6581={is_6581}): {err_2v:.2e}");
        assert!(err_3v <= 2e-5, "Shared filter 3V parity mismatch (6581={is_6581}): {err_3v:.2e}");

        // Check full GPU VRAM-dry -> SharedFilter -> Features -> Loss pipeline
        let ref_feat = compute_audio_features(&cpu_wav_3v, sr, 60, Some(gate_sec), ep_3v);
        let ref_h = eng.upload_ref_features(std::slice::from_ref(&ref_feat)).unwrap();
        let f_2v = compute_audio_features(&cpu_wav_2v, sr, 60, Some(gate_sec), ep_2v);
        let f_3v = compute_audio_features(&cpu_wav_3v, sr, 60, Some(gate_sec), ep_3v);
        let cpu_l_2v = compute_patch_loss(std::slice::from_ref(&ref_feat), &[f_2v], &genomes[0], &[1.0], 0.0);
        let cpu_l_3v = compute_patch_loss(std::slice::from_ref(&ref_feat), &[f_3v], &genomes[0], &[1.0], 0.0);

        let gpu_losses = eng
            .apply_shared_filter_losses_batch(
                &shared_in,
                &MelodicLossInputs {
                    ref_handle: &ref_h,
                    genomes: &[genomes[0], genomes[0]],
                    sample_dyns: &[1.0],
                    patch_flags: None,
                    loss_cfg: LossEvalConfig {
                        brightness: 0.0,
                        multispeed: 1,
                        include_fine_am: false,
                        fast_f1_loss: false,
                    },
                },
                batch_cfg,
            )
            .unwrap();
        assert!(
            (gpu_losses[0] - cpu_l_2v).abs() < 1e-4,
            "Shared 2V loss parity mismatch (6581={is_6581}): cpu={cpu_l_2v:.6}, gpu={:.6}",
            gpu_losses[0]
        );
        assert!(
            (gpu_losses[1] - cpu_l_3v).abs() < 1e-4,
            "Shared 3V loss parity mismatch (6581={is_6581}): cpu={cpu_l_3v:.6}, gpu={:.6}",
            gpu_losses[1]
        );
        eprintln!(
            "Phase 2 Shared Filter PASS (6581={is_6581}): err_2v={err_2v:.2e}, err_3v={err_3v:.2e}, loss_2v={:.6}, loss_3v={:.6}",
            gpu_losses[0], gpu_losses[1]
        );
    }
}

#[test]
fn test_phase3b_stft_mix_loss_and_analytic_filter_parity() {
    use crate::loss::compute_audio_features;
    let Some(eng) = require_cuda_engine_or_skip("test_phase3b_stft_mix_loss_and_analytic_filter_parity") else {
        return;
    };
    assert!(eng.has_stft_bank_gpu(), "PTX must expose STFT bank kernels");
    assert!(eng.has_analytic_filter_gpu(), "PTX must expose analytic 8580 filter kernel");

    let sr = 48000u32;
    let gate_sec = 0.50;
    let pitch = 60i32;
    let cpu_8580 = FastGt2SidRenderer::new(sr, false, 1);
    let spf = cpu_8580.samples_per_frame;

    let f_lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x60,
        filt_res: 10,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };

    // Reference wave
    let (mut ref_g, _, _) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x21,
        firstwave: 0xFF,
        ad: 0x09,
        sr_adsr: 0xA6,
        pw: 0x0800,
        midi_pitch: pitch,
        gate_sec,
        ring_mod_ratio: 1.0,
        filter: Some(&f_lp),
        is_6581: false,
        trim_test_f0: false,
    });
    ref_g.gatetimer = 0x02;
    let (ref_wav, ref_ep) = cpu_8580.synthesize_genome_ex(&ref_g, crate::sid_model::SynthNoteParams::new(pitch, gate_sec, 1.0, 1), Some(&f_lp), false, true);
    let ref_feat = compute_audio_features(&ref_wav, sr, pitch, Some(gate_sec), ref_ep);
    let ref_h = eng.upload_ref_features(&[ref_feat]).unwrap();

    // 1. Test STFT Mix Loss against full Time-Domain Cross-SID Mix Loss across varying layer configs & vols
    let (fg, f_job, nf) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x41,
        firstwave: 0xFF,
        ad: 0x08,
        sr_adsr: 0x98,
        pw: 0x0580,
        midi_pitch: pitch,
        gate_sec,
        ring_mod_ratio: 1.0,
        filter: None,
        is_6581: false,
        trim_test_f0: false,
    });
    let n_out = nf * spf;
    let (fixed_wav, fixed_ep, fixed_rp) =
        cpu_8580.synthesize_genome_with_len_exact_ex_with_peak(&fg, pitch, gate_sec, 1.0, 1, None, false, false, None, None);
    let fixed_bank = eng
        .render_fixed_wavs_to_stft_bank(&[&fixed_wav], &[fixed_ep], &[fixed_rp], n_out, sr)
        .unwrap();

    let lib_specs = [
        (0x21u8, 0x08u8, 0xA8u8, 0x0800u16, None),
        (0x21, 0x09, 0xA6, 0x0800, Some(FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x58, filt_res: 10, filt_voice_mask: 0x01, ..FilterSpec::default() })),
        (0x41, 0x0A, 0x76, 0x0380, Some(FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0xB0, filt_res: 4, filt_voice_mask: 0x01, ..FilterSpec::default() })),
        (0x11, 0x2A, 0x94, 0x0800, None),
    ];
    let mut lib_jobs = Vec::new();
    let mut lib_genomes = Vec::new();
    for &(w, ad, sra, pw, fs) in &lib_specs {
        let (g, job, _) = build_simple_genome_and_job(SimpleJobSpec {
            wave: w,
            firstwave: 0xFF,
            ad,
            sr_adsr: sra,
            pw,
            midi_pitch: pitch,
            gate_sec,
            ring_mod_ratio: 1.0,
            filter: fs.as_ref(),
            is_6581: false,
            trim_test_f0: false,
        });
        lib_jobs.push(job);
        lib_genomes.push(g);
    }
    let bank_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: false,
    };
    let lib_bank = eng
        .render_jobs_to_stft_bank(&lib_jobs, bank_cfg)
        .unwrap();

    let mut mixes = Vec::new();
    let mut mix_genomes = Vec::new();
    for (li, lg) in lib_genomes.iter().enumerate() {
        for &vol in &[3u8, 8, 15] {
            mixes.push(CrossSidMixSpec {
                layer_job_idx: li,
                fixed_idx: 0,
                layer_vol: vol,
                fixed_gain_sum: 1.0,
                midi_pitch: pitch,
                gate_sec: Some(gate_sec),
            });
            mix_genomes.push(*lg);
        }
    }
    let mix_in = CrossSidMixInputs {
        layer_jobs: &lib_jobs,
        fixed_wavs: &[&fixed_wav],
        fixed_peaks: &[fixed_ep],
        fixed_raw_peaks: &[fixed_rp],
        mixes: &mixes,
    };
    let full_losses = eng
        .render_cross_sid_layer_mix_losses(
            &mix_in,
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &mix_genomes,
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
            bank_cfg,
        )
        .unwrap();
    let full_losses_f1 = eng
        .render_cross_sid_layer_mix_losses(
            &mix_in,
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &mix_genomes,
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: true,
                },
            },
            bank_cfg,
        )
        .unwrap();
    let stft_losses = eng
        .eval_stft_mix_losses_batch(
            &lib_bank,
            &fixed_bank,
            &mixes,
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &mix_genomes,
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
        )
        .unwrap();
    assert_eq!(full_losses.len(), stft_losses.len());
    let pearson_of = |xs: &[f32], ys: &[f32]| -> f64 {
        let ma = xs.iter().map(|&v| v as f64).sum::<f64>() / xs.len() as f64;
        let mb = ys.iter().map(|&v| v as f64).sum::<f64>() / ys.len() as f64;
        let (mut cov, mut va, mut vb) = (0.0f64, 0.0f64, 0.0f64);
        for (&a, &b) in xs.iter().zip(ys.iter()) {
            let da = a as f64 - ma;
            let db = b as f64 - mb;
            cov += da * db;
            va += da * da;
            vb += db * db;
        }
        cov / (va * vb).sqrt().max(1e-12)
    };
    for i in 0..mixes.len() {
        eprintln!(
            "  mix {i:2}: full={:.5}, fast_f1={:.5}, stft={:.5}",
            full_losses[i], full_losses_f1[i], stft_losses[i]
        );
    }
    let stft_r = pearson_of(&full_losses, &stft_losses);
    let stft_r_f1 = pearson_of(&full_losses_f1, &stft_losses);
    eprintln!("Phase 3B STFT corr: vs_full={stft_r:.6}, vs_fast_f1={stft_r_f1:.6}");
    assert!(stft_r >= 0.95, "Phase 3B STFT mix loss vs_full correlation too low: full={stft_r:.6}");
    assert!(stft_r_f1 >= 0.98, "Phase 3B STFT mix loss correlation too low: full={stft_r:.6}, f1={stft_r_f1:.6}");
    eprintln!("Phase 3B Linear-STFT mix screening PASS (n={}, pearson_r={stft_r_f1:.6})", mixes.len());

    // 2. Test 8580 Analytic Filter Grid vs full time-domain filter grid across LP/BP/HP sweeps
    let dry_vram = eng
        .render_dry_batch_to_vram(
            std::slice::from_ref(&f_job),
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: false,
            },
        )
        .unwrap();
    let dry_stft = eng.extract_stft_bank_from_vram(&dry_vram, nf, spf, n_out).unwrap();
    let (dry_cpu, _, _, dry_ep) = cpu_8580.synthesize_prefilter_dry_with_len_detuned_ex(
        &fg, pitch, gate_sec, 1.0, 1, false, 0.0, true, None,
    );

    let cutoffs = [0x14u8, 0x30, 0x58, 0x88, 0xC0, 0xF0];
    let modes = [0x91u8, 0xA1, 0xC1, 0xB1]; // LP, BP, HP, LP+BP (voice 1 masked)
    let mut filter_frames = Vec::new();
    let mut filt_genomes = Vec::new();
    let mut dry_indices = Vec::new();
    let mut eps = Vec::new();
    let mut trim_f0 = Vec::new();
    let mut pitches = Vec::new();
    let mut gates = Vec::new();
    for &c in &cutoffs {
        for &md in &modes {
            filter_frames.push((vec![c; nf], vec![8u8; nf], vec![md; nf], true));
            filt_genomes.push(fg);
            dry_indices.push(0i32);
            eps.push(dry_ep);
            trim_f0.push(false);
            pitches.push(pitch);
            gates.push(Some(gate_sec));
        }
    }
    let md_in = MultiDryFilterInputs {
        dry_wavs: &[&dry_cpu],
        dry_indices: &dry_indices,
        env_peaks: &eps,
        trim_f0_per_job: &trim_f0,
        midi_pitches: &pitches,
        gate_secs: &gates,
        filter_frames: &filter_frames,
    };
    let td_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };
    let td_losses = eng
        .apply_multi_dry_filter_grid_losses_batch(
            &md_in,
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &filt_genomes,
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
            td_cfg,
        )
        .unwrap();
    let td_losses_f1 = eng
        .apply_multi_dry_filter_grid_losses_batch(
            &md_in,
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &filt_genomes,
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: true,
                },
            },
            td_cfg,
        )
        .unwrap();
    let an_losses = eng
        .eval_analytic_8580_filter_grid_losses(
            &AnalyticFilterGridInputs {
                dry_bank: &dry_stft,
                dry_indices: &dry_indices,
                filter_frames: &filter_frames,
                midi_pitches: &pitches,
                gate_secs: &gates,
                n_frames: nf,
                peak_norm: true,
            },
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &filt_genomes,
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
        )
        .unwrap();
    for i in 0..filter_frames.len() {
        eprintln!(
            "  filt {i:2} (cut=0x{:02X} mode=0x{:02X}): td_full={:.5}, td_f1={:.5}, analytic={:.5}",
            filter_frames[i].0[0], filter_frames[i].2[0], td_losses[i], td_losses_f1[i], an_losses[i]
        );
    }
    let an_r = pearson_of(&td_losses, &an_losses);
    let an_r_f1 = pearson_of(&td_losses_f1, &an_losses);
    eprintln!("Phase 3B Analytic 8580 corr: vs_full={an_r:.6}, vs_fast_f1={an_r_f1:.6}");
    assert!(an_r >= 0.99, "Phase 3B Analytic 8580 vs_full correlation too low: full={an_r:.6}");
    assert!(an_r_f1 >= 0.98, "Phase 3B Analytic 8580 filter grid correlation too low: full={an_r:.6}, f1={an_r_f1:.6}");
    eprintln!("Phase 3B Analytic 8580 Filter Grid PASS (n={}, pearson_r={an_r_f1:.6})", filter_frames.len());
}

#[test]
fn test_phase5b_gpu_drum_loss_parity() {
    use crate::drums::{compute_drum_audio_features, compute_drum_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_phase5b_gpu_drum_loss_parity") else {
        return;
    };
    assert!(eng.has_drum_loss_gpu(), "PTX must expose resid_fp_eval_drum_loss_batch");

    let sr = 48000u32;
    let gate_sec = 0.85; // > 0.80s so far_tail_curve is active too!
    let cpu_8580 = FastGt2SidRenderer::new(sr, false, 1);
    let spf = cpu_8580.samples_per_frame;

    // Reference kick+snare hybrid drum
    let mut ref_g = SidGenome {
        wt_len: 3,
        ..SidGenome::default()
    };
    ref_g.wt_wave[0] = 0x81; ref_g.wt_note[0] = 0x00;
    ref_g.wt_wave[1] = 0x11; ref_g.wt_note[1] = 0x0C;
    ref_g.wt_wave[2] = 0x81; ref_g.wt_note[2] = 0x00;
    ref_g.ad = 0x07;
    ref_g.sr = 0x45;
    let ref_filt = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x58,
        filt_res: 8,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let (ref_wav, _) = cpu_8580.synthesize_genome_ex(&ref_g, crate::sid_model::SynthNoteParams::new(48, gate_sec, 1.0, 1), Some(&ref_filt), false, true);
    let n_out = ref_wav.len();
    let ref_df = compute_drum_audio_features(&ref_wav, sr);
    let ref_h = eng.upload_drum_ref_features(std::slice::from_ref(&ref_df), sr, n_out).unwrap();

    let configs = [
        (0x81u8, 0x07u8, 0x45u8, 48i32, Some(ref_filt)),
        (0x41u8, 0x09u8, 0x86u8, 52i32, Some(FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x70, filt_res: 10, filt_voice_mask: 0x01, ..FilterSpec::default() })),
        (0x11u8, 0x06u8, 0x24u8, 45i32, None),
        (0x81u8, 0x04u8, 0x13u8, 60i32, None),
    ];
    let mut jobs = Vec::new();
    let mut genomes = Vec::new();
    let mut cpu_wavs = Vec::new();
    let mut cpu_losses = Vec::new();
    let mut nf_common = 0usize;
    for &(wave, ad, sra, pitch, fs) in &configs {
        let (g, _, _) = build_simple_genome_and_job(SimpleJobSpec {
            wave,
            firstwave: 0xFF,
            ad,
            sr_adsr: sra,
            pw: 0x0600,
            midi_pitch: pitch,
            gate_sec,
            ring_mod_ratio: 1.0,
            filter: fs.as_ref(),
            is_6581: false,
            trim_test_f0: false,
        });
        let vf = cpu_8580.build_voice_frames(&g, pitch, gate_sec, 1.0, 1, false, None, 0.0);
        nf_common = vf.n_frames;
        let (frame_cut, frame_res, frame_fmode) = cpu_8580.compute_filter_frames_raw(fs.as_ref(), vf.n_frames, pitch);
        let voice_is_filtered = fs.as_ref().is_some_and(|f| f.filt_enabled != 0 && (f.filt_voice_mask & 0x01) != 0);
        jobs.push(GpuNoteJob {
            frame_ctrl: vf.frame_ctrl,
            frame_freq: vf.frame_freq,
            frame_pw: vf.frame_pw,
            frame_ad: vf.frame_ad,
            frame_sr: vf.frame_sr,
            frame_cut,
            frame_res,
            frame_fmode,
            voice_is_filtered,
            trim_test_f0: false,
            ring_mod_ratio: 1.0,
            mod_ratio_end: 0.0,
            mod_sweep_ticks: 0,
        });
        let (cw, _) = cpu_8580.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(pitch, gate_sec, 1.0, 1), fs.as_ref(), false, true);
        assert_eq!(cw.len(), n_out);
        let cdf = compute_drum_audio_features(&cw, sr);
        cpu_losses.push(compute_drum_patch_loss(&ref_df, &cdf, Some(&g)));
        cpu_wavs.push(cw);
        genomes.push(g);
    }

    let drum_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf_common,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: false,
    };
    let (gpu_wavs, _, _) = eng
        .render_fused_batch(&jobs, FusedBatchConfig { peak_norm: true, ..drum_cfg })
        .unwrap();
    let gpu_losses = eng
        .render_fused_drum_losses_batch(&jobs, &ref_h, &genomes, drum_cfg)
        .unwrap();
    assert_eq!(gpu_losses.len(), cpu_losses.len());
    for (i, (&cl, &gl)) in cpu_losses.iter().zip(gpu_losses.iter()).enumerate() {
        let wav_err = max_abs_diff(&cpu_wavs[i], &gpu_wavs[i]);
        let gpu_w_cpu_loss = compute_drum_patch_loss(&ref_df, &compute_drum_audio_features(&gpu_wavs[i], sr), Some(&genomes[i]));
        let diff = (cl - gl).abs();
        let gpu_wav_diff = (gpu_w_cpu_loss - gl).abs();
        eprintln!(
            "Phase 5B Drum Fused cand {i}: wav_err={wav_err:.2e}, cpu={cl:.6}, gpu_w_cpu={gpu_w_cpu_loss:.6}, gpu={gl:.6}, diff={diff:.2e}"
        );
        assert!(
            wav_err <= 5e-5,
            "Phase 5B drum waveform parity mismatch (cand {i}): max_abs_err={wav_err:.3e}"
        );
        assert!(
            gpu_wav_diff < 1e-3,
            "Phase 5B drum GPU-wav CPU-loss vs GPU-loss mismatch (cand {i}): |{gpu_w_cpu_loss:.6} - {gl:.6}| = {gpu_wav_diff:.2e}"
        );
        assert!(
            diff < 1e-3,
            "Phase 5B drum loss parity mismatch (cand {i}): cpu={cl:.6}, gpu={gl:.6}, diff={diff:.2e}"
        );
    }

    // Also verify Multi-Dry Drum Filter Grid parity
    let (dry_g, _, _) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x81,
        firstwave: 0xFF,
        ad: 0x07,
        sr_adsr: 0x45,
        pw: 0x0600,
        midi_pitch: 48,
        gate_sec,
        ring_mod_ratio: 1.0,
        filter: None,
        is_6581: false,
        trim_test_f0: false,
    });
    let (dry_wav, _, _, _) = cpu_8580.synthesize_prefilter_dry_with_len_detuned_ex(&dry_g, 48, gate_sec, 1.0, 1, false, 0.0, true, None);
    let fg_specs = vec![
        (vec![0x38u8; nf_common], vec![6u8; nf_common], vec![0x90u8; nf_common], true),
        (vec![0x88u8; nf_common], vec![12u8; nf_common], vec![0xA0u8; nf_common], true),
    ];
    let fg_gpu = eng
        .apply_multi_dry_drum_filter_grid_losses(
            &DrumFilterGridInputs {
                dry_wavs: &[&dry_wav],
                dry_indices: &[0, 0],
                trim_f0_per_job: &[false, false],
                filter_frames: &fg_specs,
            },
            &ref_h,
            &[dry_g, dry_g],
            drum_cfg,
        )
        .unwrap();
    let (fg_cpu_wavs, _) = eng.apply_filter_grid_batch(&dry_wav, &fg_specs, false, drum_cfg).unwrap();
    for (i, w) in fg_cpu_wavs.iter().enumerate() {
        let cdf = compute_drum_audio_features(w, sr);
        let cl = compute_drum_patch_loss(&ref_df, &cdf, Some(&dry_g));
        let diff = (cl - fg_gpu[i]).abs();
        assert!(diff < 1e-3, "Phase 5B Drum FG mismatch ({i}): cpu={cl:.6}, gpu={:.6}", fg_gpu[i]);
    }
    eprintln!("Phase 5B GPU Drum Loss + Multi-Dry FG parity PASS (< 1e-3)");
}

#[test]
fn test_speedup_8580_1x_and_extfilt_ramp_parity() {
    let Some(eng) = require_cuda_engine_or_skip("test_speedup_8580_1x_and_extfilt_ramp_parity") else {
        return;
    };

    let lp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x48,
        filt_res: 7,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let lp_hq = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x38,
        filt_res: 14,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let bp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xA0,
        filt_cutoff: 0x68,
        filt_res: 10,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let hp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xC0,
        filt_cutoff: 0x52,
        filt_res: 8,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let notch = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xD0,
        filt_cutoff: 0x5A,
        filt_res: 6,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let lpbp = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xB0,
        filt_cutoff: 0x70,
        filt_res: 11,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let sweep = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0xC0,
        filt_res: 9,
        filt_voice_mask: 0x01,
        filt_env_ticks: 16,
        filt_env_start: 0x18,
        filt_env_step: 6,
        ..FilterSpec::default()
    };

    for &sr in &[24000u32, 48000u32] {
        let cpu_8580 = FastGt2SidRenderer::new(sr, false, 1);
        let cpu_6581 = FastGt2SidRenderer::new(sr, true, 1);
        let spf = cpu_8580.samples_per_frame;
        type ParityCase<'a> = (&'a str, u8, u8, u16, i32, Option<&'a FilterSpec>);
        let cases: &[ParityCase<'_>] = &[
            ("8580 1x Tri unfilt",    0x11, 0xFF, 0x0800, 60, None),
            ("8580 1x Saw unfilt",    0x21, 0xFF, 0x0800, 52, None),
            ("8580 1x Pulse unfilt",  0x41, 0xFF, 0x0380, 57, None),
            ("8580 1x Comb unfilt",   0x51, 0xFF, 0x0500, 64, None),
            ("8580 1x Ring unfilt",   0x15, 0xFF, 0x0800, 62, None),
            ("8580 1x Sync unfilt",   0x23, 0xFF, 0x0800, 65, None),
            ("8580 1x Pulse LP",      0x41, 0xFF, 0x0500, 55, Some(&lp)),
            ("8580 1x Saw LP HiQ",    0x21, 0xFF, 0x0800, 50, Some(&lp_hq)),
            ("8580 1x Pulse BP",      0x41, 0xFF, 0x0400, 58, Some(&bp)),
            ("8580 1x Comb HP",       0x51, 0xFF, 0x0600, 60, Some(&hp)),
            ("8580 1x Saw Notch",     0x21, 0xFF, 0x0800, 54, Some(&notch)),
            ("8580 1x Tri LP+BP",     0x11, 0xFF, 0x0800, 62, Some(&lpbp)),
            ("8580 1x Noise unfilt",  0x81, 0xFF, 0x0800, 60, None),
            ("8580 1x Saw LP Sweep",  0x21, 0xFF, 0x0800, 52, Some(&sweep)),
        ];
        let gate_sec = 0.28;
        let mut jobs = Vec::new();
        let mut jobs_6581 = Vec::new();
        let mut cpu_wavs = Vec::new();
        let mut cpu_6581_wavs = Vec::new();
        let mut n_out = 0usize;
        let mut nf = 0usize;
        for &(name, w, fw, pw, pitch, fs) in cases {
            let (g, mut job, _) = build_simple_genome_and_job(SimpleJobSpec {
                wave: w,
                firstwave: fw,
                ad: 0x16,
                sr_adsr: 0x94,
                pw,
                midi_pitch: pitch,
                gate_sec,
                ring_mod_ratio: 1.0,
                filter: fs,
                is_6581: false,
                trim_test_f0: false,
            });
            let (_, mut job_6581, _) = build_simple_genome_and_job(SimpleJobSpec {
                wave: w,
                firstwave: fw,
                ad: 0x16,
                sr_adsr: 0x94,
                pw,
                midi_pitch: pitch,
                gate_sec,
                ring_mod_ratio: 1.0,
                filter: fs,
                is_6581: true,
                trim_test_f0: false,
            });
            if let Some(fspec) = fs {
                if fspec.filt_env_ticks > 0 && fspec.filt_env_step != 0 {
                    let (fc, fr, fm) = cpu_8580.compute_filter_frames_raw(Some(fspec), job.frame_ctrl.len(), pitch);
                    job.frame_cut = fc;
                    job.frame_res = fr;
                    job.frame_fmode = fm;
                    let (fc6, fr6, fm6) = cpu_6581.compute_filter_frames_raw(Some(fspec), job_6581.frame_ctrl.len(), pitch);
                    job_6581.frame_cut = fc6;
                    job_6581.frame_res = fr6;
                    job_6581.frame_fmode = fm6;
                }
            }
            let (cw, _) = cpu_8580.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(pitch, gate_sec, 1.0, 1), fs, false, false);
            let (cw6, _) = cpu_6581.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(pitch, gate_sec, 1.0, 1), fs, false, false);
            nf = nf.max(job.frame_ctrl.len());
            n_out = cw.len();
            cpu_wavs.push((name, cw));
            cpu_6581_wavs.push((name, cw6));
            jobs.push(job);
            jobs_6581.push(job_6581);
        }
        let cfg_1x = FusedBatchConfig {
            sample_rate: sr,
            is_6581: false,
            aa_decimation: false,
            n_frames: nf,
            samples_per_frame: spf,
            n_out_samples: n_out,
            peak_norm: true,
        };
        let (gpu_wavs, _, _) = eng
            .render_fused_batch(&jobs, cfg_1x)
            .unwrap();
        let (gpu_wavs_aa_false_6581, _, _) = eng
            .render_fused_batch(&jobs_6581, FusedBatchConfig { is_6581: true, aa_decimation: false, ..cfg_1x })
            .unwrap();
        assert_eq!(gpu_wavs_aa_false_6581.len(), jobs_6581.len());

        let mut worst = 0.0f32;
        for (i, (name, cw)) in cpu_wavs.iter().enumerate() {
            let err = max_abs_diff(cw, &gpu_wavs[i]);
            worst = worst.max(err);
            let tol = if name.contains("Saw") || name.contains("Tri") {
                5e-4
            } else {
                2e-5
            };
            assert!(
                err <= tol,
                "8580 1x sr={sr} {name} parity mismatch: max_abs_err={err:.3e} > tol={tol:.1e}"
            );
            let err_6581 = max_abs_diff(&cpu_6581_wavs[i].1, &gpu_wavs_aa_false_6581[i]);
            assert!(
                err_6581 <= 5e-4,
                "6581 1x aa=false sr={sr} {name} parity mismatch: max_abs_err={err_6581:.3e} > 5e-4"
            );
        }

        // Also verify 1x apply_filter_grid (unfiltered clock_ramp_n)
        let (dry_g, _, _) = build_simple_genome_and_job(SimpleJobSpec {
            wave: 0x41,
            firstwave: 0xFF,
            ad: 0x16,
            sr_adsr: 0x94,
            pw: 0x0400,
            midi_pitch: 57,
            gate_sec,
            ring_mod_ratio: 1.0,
            filter: None,
            is_6581: false,
            trim_test_f0: false,
        });
        let (dry_cpu, _, _, _) = cpu_8580.synthesize_prefilter_dry_with_len_detuned_ex(&dry_g, 57, gate_sec, 1.0, 1, false, 0.0, false, None);
        let unfilt_frames = build_static_filter_frames(None, false, nf, 57);
        let (fg_gpu, _) = eng
            .apply_filter_grid_batch(&dry_cpu, &[unfilt_frames], false, cfg_1x)
            .unwrap();
        let fg_cpu = cpu_8580.synthesize_genome_ex(&dry_g, crate::sid_model::SynthNoteParams::new(57, gate_sec, 1.0, 1), None, false, false).0;
        let fg_err = max_abs_diff(&fg_cpu, &fg_gpu[0]);
        assert!(fg_err <= 2e-5, "8580 1x apply_filter unfilt mismatch: {fg_err:.3e}");

        eprintln!("8580/6581 1x parity sr={sr} PASS (worst_fused={worst:.2e}, apply_filter={fg_err:.2e})");
    }
}

#[test]
#[ignore = "CUDA throughput benchmark; run with -- --ignored --test-threads=1"]
fn bench_8580_1x_24khz_1024_note_throughput() {
    let Some(eng) = require_cuda_engine_or_skip("bench_8580_1x_24khz_1024_note_throughput") else {
        return;
    };
    let lp_hq = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x38,
        filt_res: 14,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let sr = 24000u32;
    let cpu_24k = FastGt2SidRenderer::new(sr, false, 1);
    let spf = cpu_24k.samples_per_frame;
    let gate_sec = 0.25;
    let (g, base_job, _) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x41,
        firstwave: 0xFF,
        ad: 0x16,
        sr_adsr: 0x94,
        pw: 0x0400,
        midi_pitch: 60,
        gate_sec,
        ring_mod_ratio: 1.0,
        filter: None,
        is_6581: false,
        trim_test_f0: false,
    });
    let nf = base_job.frame_ctrl.len();
    let n_out = cpu_24k.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(60, gate_sec, 1.0, 1), None, false, false).0.len();
    let cfg_24k = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: false,
        n_frames: nf,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: false,
    };
    let batch: Vec<GpuNoteJob> = (0..1024).map(|_| base_job.clone()).collect();
    let _ = eng.render_fused_batch(&batch, cfg_24k).unwrap();
    let t0 = std::time::Instant::now();
    let (wavs, _, _) = eng.render_fused_batch(&batch, cfg_24k).unwrap();
    let dt_ms = t0.elapsed().as_secs_f64() * 1e3;
    assert_eq!(wavs.len(), 1024);

    let (_, filt_job, _) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x41,
        firstwave: 0xFF,
        ad: 0x16,
        sr_adsr: 0x94,
        pw: 0x0400,
        midi_pitch: 60,
        gate_sec,
        ring_mod_ratio: 1.0,
        filter: Some(&lp_hq),
        is_6581: false,
        trim_test_f0: false,
    });
    let filt_batch: Vec<GpuNoteJob> = (0..1024).map(|_| filt_job.clone()).collect();
    let _ = eng.render_fused_batch(&filt_batch[..64], cfg_24k).unwrap();
    let t1 = std::time::Instant::now();
    let (fwavs, _, _) = eng.render_fused_batch(&filt_batch, cfg_24k).unwrap();
    let fdt_ms = t1.elapsed().as_secs_f64() * 1e3;
    assert_eq!(fwavs.len(), 1024);
    eprintln!("8580 1x @ 24kHz benchmark: 1024 notes unfilt={dt_ms:.2}ms, filt={fdt_ms:.2}ms");
}

#[test]
fn test_four_stream_concurrent_loss_and_wav_parity() {
    use crate::loss::compute_audio_features;
    let Some(eng_lease) = require_cuda_engine_or_skip("test_four_stream_concurrent_loss_and_wav_parity") else {
        return;
    };
    let eng = eng_lease.eng;

    let sr = 24000u32;
    let cpu_8580 = FastGt2SidRenderer::new(sr, false, 1);
    let spf = cpu_8580.samples_per_frame;
    let gate_sec = 0.25;
    let pitches = [48i32, 60, 67];
    let mut ref_feats = Vec::with_capacity(pitches.len());
    for &p in &pitches {
        let (rg, _, _) = build_simple_genome_and_job(SimpleJobSpec {
            wave: 0x41,
            firstwave: 0xFF,
            ad: 0x17,
            sr_adsr: 0x94,
            pw: 0x0500,
            midi_pitch: p,
            gate_sec,
            ring_mod_ratio: 1.0,
            filter: None,
            is_6581: false,
            trim_test_f0: false,
        });
        let (rw, _) = cpu_8580.synthesize_genome_ex(&rg, crate::sid_model::SynthNoteParams::new(p, gate_sec, 1.0, 1), None, false, true);
        ref_feats.push(compute_audio_features(&rw, sr, p, Some(gate_sec), 0.0));
    }
    let n_out = cpu_8580
        .synthesize_genome_ex(&SidGenome::default(), crate::sid_model::SynthNoteParams::new(60, gate_sec, 1.0, 1), None, false, false)
        .0
        .len();
    let ref_h = eng.upload_ref_features(&ref_feats).unwrap();

    let n_cands = 32usize;
    let mut genomes = Vec::with_capacity(n_cands);
    let mut jobs = Vec::with_capacity(n_cands * pitches.len());
    let mut job_pitches = Vec::with_capacity(n_cands * pitches.len());
    let mut job_gates = Vec::with_capacity(n_cands * pitches.len());
    let mut nf = 0usize;
    for c in 0..n_cands {
        let pw = 0x0200u16 + ((c as u16) * 0x0040);
        let wave = if c % 3 == 0 { 0x41 } else if c % 3 == 1 { 0x21 } else { 0x11 };
        let mut g_base = None;
        for &p in &pitches {
            let (g, job, _) = build_simple_genome_and_job(SimpleJobSpec {
                wave,
                firstwave: 0xFF,
                ad: 0x17,
                sr_adsr: 0x94,
                pw,
                midi_pitch: p,
                gate_sec,
                ring_mod_ratio: 1.0,
                filter: None,
                is_6581: false,
                trim_test_f0: false,
            });
            nf = nf.max(job.frame_ctrl.len());
            jobs.push(job);
            job_pitches.push(p);
            job_gates.push(Some(gate_sec));
            g_base = Some(g);
        }
        genomes.push(g_base.unwrap());
    }
    let sample_dyns = vec![1.0f32; pitches.len()];
    let cfg_4s = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: false,
        n_frames: nf,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };
    let loss_in_4s = MelodicLossInputs {
        ref_handle: &ref_h,
        genomes: &genomes,
        sample_dyns: &sample_dyns,
        patch_flags: None,
        loss_cfg: LossEvalConfig {
            brightness: 0.0,
            multispeed: 1,
            include_fine_am: false,
            fast_f1_loss: false,
        },
    };
    let ref_losses = eng
        .render_fused_losses_batch(&jobs, &job_pitches, &job_gates, &loss_in_4s, cfg_4s)
        .unwrap();
    let (ref_wavs, _, _) = eng
        .render_fused_batch(&jobs[..8], cfg_4s)
        .unwrap();

    let t0 = std::time::Instant::now();
    std::thread::scope(|s| {
        for tid in 0..4usize {
            let ref_h_ref = &ref_h;
            let jobs_ref = &jobs;
            let genomes_ref = &genomes;
            let jp_ref = &job_pitches;
            let jg_ref = &job_gates;
            let dyns_ref = &sample_dyns;
            let ref_losses_ref = &ref_losses;
            let ref_wavs_ref = &ref_wavs;
            s.spawn(move || {
                for iter in 0..4usize {
                    let gl = eng
                        .render_fused_losses_batch(
                            jobs_ref,
                            jp_ref,
                            jg_ref,
                            &MelodicLossInputs {
                                ref_handle: ref_h_ref,
                                genomes: genomes_ref,
                                sample_dyns: dyns_ref,
                                patch_flags: None,
                                loss_cfg: LossEvalConfig {
                                    brightness: 0.0,
                                    multispeed: 1,
                                    include_fine_am: false,
                                    fast_f1_loss: false,
                                },
                            },
                            cfg_4s,
                        )
                        .unwrap();
                    assert_eq!(gl.len(), ref_losses_ref.len());
                    for (i, (&a, &b)) in ref_losses_ref.iter().zip(gl.iter()).enumerate() {
                        assert!(
                            (a - b).abs() <= 1e-6,
                            "thread {tid} iter {iter} loss[{i}] mismatch: {a} vs {b}"
                        );
                    }
                    let (gw, _, _) = eng
                        .render_fused_batch(&jobs_ref[..8], cfg_4s)
                        .unwrap();
                    for i in 0..8 {
                        assert!(max_abs_diff(&ref_wavs_ref[i], &gw[i]) <= 1e-6);
                    }
                }
            });
        }
    });
    let dt_ms = t0.elapsed().as_secs_f64() * 1e3;
    eprintln!("4-thread concurrent 4x stream pool test PASS (16 rounds x 96 notes in {dt_ms:.2}ms)");
}

#[test]
fn test_ftbl_voice_mask_cpu_gpu_parity() {
    let Some(eng) = require_cuda_engine_or_skip("test_ftbl_voice_mask_cpu_gpu_parity") else {
        return;
    };
    let sr = 48_000u32;
    let gate_sec = 0.30;

    let mut g_ch0 = SidGenome {
        role_ch: 0,
        firstwave: 0x21,
        wt_len: 1,
        ..SidGenome::default()
    };
    g_ch0.wt_wave[0] = 0x21;
    g_ch0.ad = 0x09;
    g_ch0.sr = 0xA6;

    // Case 1: static filt_voice_mask == 0x00, but FTBL row 0 enables voice 1 (0x01)
    let mut fs_ftbl_only = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xC0,
        filt_cutoff: 0xF0,
        filt_res: 0x08,
        filt_voice_mask: 0x00,
        ft_len: 2,
        ft_loop: -1,
        ..Default::default()
    };
    fs_ftbl_only.ft_l[0] = 0xC0;
    fs_ftbl_only.ft_r[0] = 0x81;
    fs_ftbl_only.ft_l[1] = 0x00;
    fs_ftbl_only.ft_r[1] = 0xF0;

    // Case 2: FTBL starts filtered (0x81), then switches mid-note to mask 0x00 (bypass) / 0x02 (other voice)
    let mut fs_ftbl_toggle = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xC0,
        filt_cutoff: 0xF0,
        filt_res: 0x08,
        filt_voice_mask: 0x01,
        ft_len: 5,
        ft_loop: -1,
        ..Default::default()
    };
    fs_ftbl_toggle.ft_l[0] = 0xC0;
    fs_ftbl_toggle.ft_r[0] = 0x81;
    fs_ftbl_toggle.ft_l[1] = 0x00;
    fs_ftbl_toggle.ft_r[1] = 0xF0;
    fs_ftbl_toggle.ft_l[2] = 0x04;
    fs_ftbl_toggle.ft_r[2] = 0x00;
    fs_ftbl_toggle.ft_l[3] = 0xC0;
    fs_ftbl_toggle.ft_r[3] = 0x82; // voice 2 only -> must bypass voice 1!
    fs_ftbl_toggle.ft_l[4] = 0x00;
    fs_ftbl_toggle.ft_r[4] = 0xF0;

    // Case 3: role_ch == 2 (voice_bit = 0x04), FTBL row enables 0x04
    let mut g_ch2 = g_ch0;
    g_ch2.role_ch = 2;
    let mut fs_ch2 = fs_ftbl_only;
    fs_ch2.ft_r[0] = 0x84;

    let cases: [(&str, &SidGenome, &FilterSpec); 3] = [
        ("ftbl_only_mask_zero_static", &g_ch0, &fs_ftbl_only),
        ("ftbl_midnote_bypass_other_voice", &g_ch0, &fs_ftbl_toggle),
        ("role_ch2_ftbl_voice_bit", &g_ch2, &fs_ch2),
    ];

    for is_6581 in [false, true] {
        let renderer = FastGt2SidRenderer::new(sr, is_6581, 1);
        let spf = renderer.samples_per_frame;
        for (name, g, fs) in cases {
            let vf = renderer.build_voice_frames(g, 60, gate_sec, 1.0, 1, false, None, 0.0);
            let voice_bit = 1u8 << (g.role_ch & 0x07);
            let voice_is_filtered = crate::sid_model::filter_is_active_for_voice_bit(fs, voice_bit);
            assert!(voice_is_filtered, "{name} (6581={is_6581}): expected voice_is_filtered=true");
            let (frame_cut, frame_res, mut frame_fmode) =
                renderer.compute_filter_frames_raw(Some(fs), vf.n_frames, 60);
            crate::sid_model::normalize_fmode_for_single_voice(&mut frame_fmode, voice_bit);

            let nf = vf.n_frames;
            let n_out = nf * spf;
            let job = GpuNoteJob {
                frame_ctrl: vf.frame_ctrl,
                frame_freq: vf.frame_freq,
                frame_pw: vf.frame_pw,
                frame_ad: vf.frame_ad,
                frame_sr: vf.frame_sr,
                frame_cut: frame_cut.clone(),
                frame_res: frame_res.clone(),
                frame_fmode: frame_fmode.clone(),
                voice_is_filtered,
                trim_test_f0: false,
                ring_mod_ratio: g.ring_mod_ratio,
                mod_ratio_end: g.mod_ratio_end,
                mod_sweep_ticks: g.mod_sweep_ticks,
            };
            let (cpu_wav, _) =
                renderer.synthesize_genome_ex(g, crate::sid_model::SynthNoteParams::new(60, gate_sec, 1.0, 1), Some(fs), false, true);
            let cfg_filt = FusedBatchConfig {
                sample_rate: sr,
                is_6581,
                aa_decimation: true,
                n_frames: nf,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            };
            let (gpu_wavs, _, _) = eng
                .render_fused_batch(&[job], cfg_filt)
                .unwrap();
            let fused_err = max_abs_diff(&cpu_wav, &gpu_wavs[0]);
            assert!(
                fused_err <= 5e-5,
                "{name} (6581={is_6581}) fused CPU/GPU parity mismatch: max_abs_err={fused_err:.3e}"
            );

            let (dry, dry_nf, _, _) =
                renderer.synthesize_prefilter_dry_ex(g, crate::sid_model::SynthNoteParams::new(60, gate_sec, 1.0, 1), false, true);
            let (grid_outs, _) = eng
                .apply_filter_grid_batch(
                    &dry,
                    &[(frame_cut, frame_res, frame_fmode, voice_is_filtered)],
                    false,
                    FusedBatchConfig {
                        n_frames: dry_nf,
                        peak_norm: false,
                        ..cfg_filt
                    },
                )
                .unwrap();
            let grid_err = max_abs_diff(&cpu_wav, &grid_outs[0]);
            assert!(
                grid_err <= 5e-5,
                "{name} (6581={is_6581}) apply_filter_grid CPU/GPU parity mismatch: max_abs_err={grid_err:.3e}"
            );
        }
    }
}

#[test]
fn test_stage2_no_wf_cold_start_and_invariants() {
    let mut g = SidGenome {
        ad: 0x59,
        sr: 0xA8,
        gatetimer: 0x82,
        firstwave: 0xFF,
        wt_len: 2,
        ..SidGenome::default()
    };
    g.wt_wave[0] = 0x81;
    g.wt_note[0] = 0xD8;
    g.wt_wave[1] = 0xF5;
    g.wt_note[1] = 0x5C;

    // enforce_nohr_noise_invariant must NOT strip leading 0x81 when only 0xF5 command follows
    crate::sid_model::enforce_nohr_noise_invariant(&mut g, 4);
    assert!(
        crate::sid_model::genome_has_explicit_waveform(&g),
        "enforce_nohr_noise_invariant stripped 0x81 into a NO_WF [0xF5:5C] genome!"
    );

    // Cold-start parity: an explicitly NO_WF genome ([0xF5:5C], FW=0xFF) must produce zero signal (no invented 0x41!)
    let mut no_wf = SidGenome {
        ad: 0x09,
        sr: 0xF8,
        firstwave: 0xFF,
        wt_len: 1,
        ..SidGenome::default()
    };
    no_wf.wt_wave[0] = 0xF5;
    no_wf.wt_note[0] = 0x5C;
    assert!(!crate::sid_model::genome_has_explicit_waveform(&no_wf));
    let renderer = FastGt2SidRenderer::new(24_000, false, 1);
    let (wav, _) = renderer.synthesize_genome_ex(&no_wf, crate::sid_model::SynthNoteParams::new(60, 0.30, 1.0, 1), None, false, true);
    let peak = wav.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    assert!(
        peak < 1e-4,
        "NO_WF genome must stay silent under GT2 cold-start parity (no invented 0x41), got peak={peak}"
    );

    // enforce_explicit_waveform_invariant repairs NO_WF genomes cleanly
    crate::sid_model::enforce_explicit_waveform_invariant(&mut no_wf, 0x21);
    assert!(crate::sid_model::genome_has_explicit_waveform(&no_wf));
}

#[test]
fn test_stage2_dc_offset_and_wiener_khinchin_gpu_parity() {
    use crate::loss::{compute_audio_features, compute_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_stage2_dc_offset_and_wiener_khinchin_gpu_parity") else {
        return;
    };
    let sr = 24_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let gate_sec = 0.40f64;

    // 1. High-DC-offset narrow pulse vs clean sawtooth at low bass E2 (MIDI 40 = 82.4 Hz)
    let mut g_dc = SidGenome {
        ad: 0x08,
        sr: 0xF6,
        firstwave: 0xFF,
        wt_len: 1,
        ..SidGenome::default()
    };
    g_dc.wt_wave[0] = 0x41;
    g_dc.pt_init = 0x0040; // extreme asymmetric pulse -> strong time-domain DC offset

    let mut g_saw = SidGenome {
        ad: 0x08,
        sr: 0xF6,
        firstwave: 0xFF,
        wt_len: 1,
        ..SidGenome::default()
    };
    g_saw.wt_wave[0] = 0x21;

    let mut g_noise = SidGenome {
        ad: 0x08,
        sr: 0xF6,
        firstwave: 0xFF,
        wt_len: 1,
        ..SidGenome::default()
    };
    g_noise.wt_wave[0] = 0x81;
    g_noise.wt_note[0] = 0xD8;

    let genomes = [g_dc, g_saw, g_noise];
    let pitches = [40i32, 40, 60];
    let gates = [Some(gate_sec), Some(gate_sec), Some(gate_sec)];

    let mut jobs = Vec::new();
    let mut cpu_feats = Vec::new();
    let mut nf_common = 0usize;
    for i in 0..genomes.len() {
        let vf = renderer.build_voice_frames(&genomes[i], pitches[i], gate_sec, 1.0, 1, false, None, 0.0);
        nf_common = vf.n_frames;
        let (cw, ep) = renderer.synthesize_genome_ex(&genomes[i], crate::sid_model::SynthNoteParams::new(pitches[i], gate_sec, 1.0, 1), None, false, true);
        cpu_feats.push(compute_audio_features(&cw, sr, pitches[i], gates[i], ep));
        jobs.push(GpuNoteJob {
            frame_ctrl: vf.frame_ctrl,
            frame_freq: vf.frame_freq,
            frame_pw: vf.frame_pw,
            frame_ad: vf.frame_ad,
            frame_sr: vf.frame_sr,
            frame_cut: vec![0xFF; nf_common],
            frame_res: vec![0; nf_common],
            frame_fmode: vec![0x90; nf_common],
            voice_is_filtered: false,
            trim_test_f0: false,
            ring_mod_ratio: genomes[i].ring_mod_ratio,
            mod_ratio_end: genomes[i].mod_ratio_end,
            mod_sweep_ticks: genomes[i].mod_sweep_ticks,
        });
    }

    let n_out = nf_common * spf;
    let gpu_feats = eng
        .render_fused_features_batch(
            &jobs,
            &pitches,
            &gates,
            None,
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf_common,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )
        .expect("GPU feature extraction failed");

    for i in 0..genomes.len() {
        let diff = (cpu_feats[i].max_dc_offset - gpu_feats[i].max_dc_offset).abs();
        assert!(
            diff <= 2e-3,
            "max_dc_offset CPU/GPU parity mismatch for case {i}: cpu={:.6}, gpu={:.6} (gpu raw_pk={:.6}, raw_rms={:.6}, n_frames={}, e_acf={:.4}, s_acf={:.4})",
            cpu_feats[i].max_dc_offset,
            gpu_feats[i].max_dc_offset,
            gpu_feats[i].raw_peak,
            gpu_feats[i].raw_rms,
            gpu_feats[i].n_frames,
            gpu_feats[i].early_acf,
            gpu_feats[i].sust_acf
        );
    }
    assert!(
        cpu_feats[0].max_dc_offset > cpu_feats[1].max_dc_offset + 0.35,
        "Extreme narrow pulse must exhibit much larger pre-DC-blocker DC offset than saw: pulse={:.3}, saw={:.3}",
        cpu_feats[0].max_dc_offset,
        cpu_feats[1].max_dc_offset
    );

    // 2. Verify tonal-strength-scaled sustain ACF penalty strongly prefers tonal saw over 0x81 noise for a tonal reference
    let mut ref_tonal = cpu_feats[1].clone();
    ref_tonal.tonal_strength = 0.90;
    let loss_tonal = compute_patch_loss(
        std::slice::from_ref(&ref_tonal),
        std::slice::from_ref(&cpu_feats[1]),
        &g_saw,
        &[1.0],
        0.0,
    );
    let loss_noise = compute_patch_loss(
        std::slice::from_ref(&ref_tonal),
        std::slice::from_ref(&cpu_feats[2]),
        &g_noise,
        &[1.0],
        0.0,
    );
    assert!(
        loss_noise > loss_tonal + 2.0,
        "Pure 0x81 noise must be heavily penalized against tonal ref: noise={loss_noise:.3}, tonal={loss_tonal:.3}"
    );

    // 3. Exercise BOTH pure-STFT GPU kernels (resid_fp_analytic_filter_loss_batch & resid_fp_mix_stft_loss_batch)
    // with gate_sec = 0.60s so Stage F1 (last_aud_f >= sust_s0 + 8) is active and would immediately expose any
    // S.s_mean_pow clobber, DC scaling bias, or broken Wiener-Khinchin ACF.
    let gate_long = 0.60f64;
    let pitch_mid = 60i32;
    let (ref_wav_l, ref_ep_l) = renderer.synthesize_genome_ex(&g_saw, crate::sid_model::SynthNoteParams::new(pitch_mid, gate_long, 1.0, 1), None, false, true);
    let mut ref_feat_l = compute_audio_features(&ref_wav_l, sr, pitch_mid, Some(gate_long), ref_ep_l);
    ref_feat_l.tonal_strength = 0.90;
    let ref_h = eng.upload_ref_features(&[ref_feat_l.clone()]).expect("upload_ref_features failed");

    let (dry_saw, nf_l, _, ep_saw) = renderer.synthesize_prefilter_dry_ex(&g_saw, crate::sid_model::SynthNoteParams::new(pitch_mid, gate_long, 1.0, 1), false, true);
    let (dry_dc, _, _, ep_dc) = renderer.synthesize_prefilter_dry_ex(&g_dc, crate::sid_model::SynthNoteParams::new(pitch_mid, gate_long, 1.0, 1), false, true);
    let (dry_noise, _, _, ep_noise) = renderer.synthesize_prefilter_dry_ex(&g_noise, crate::sid_model::SynthNoteParams::new(pitch_mid, gate_long, 1.0, 1), false, true);
    let n_out_l = nf_l * spf;

    let mut stft_jobs = Vec::with_capacity(3);
    for g in [g_saw, g_dc, g_noise] {
        let vf = renderer.build_voice_frames(&g, pitch_mid, gate_long, 1.0, 1, false, None, 0.0);
        stft_jobs.push(GpuNoteJob {
            frame_ctrl: vf.frame_ctrl,
            frame_freq: vf.frame_freq,
            frame_pw: vf.frame_pw,
            frame_ad: vf.frame_ad,
            frame_sr: vf.frame_sr,
            frame_cut: vec![0xFF; nf_l],
            frame_res: vec![0; nf_l],
            frame_fmode: vec![0x90; nf_l],
            voice_is_filtered: false,
            trim_test_f0: false,
            ring_mod_ratio: g.ring_mod_ratio,
            mod_ratio_end: g.mod_ratio_end,
            mod_sweep_ticks: g.mod_sweep_ticks,
        });
    }
    let dry_vram = eng
        .render_dry_batch_to_vram(
            &stft_jobs,
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf_l,
                samples_per_frame: spf,
                n_out_samples: n_out_l,
                peak_norm: false,
            },
        )
        .expect("render_dry_batch_to_vram failed");
    let dry_stft = eng
        .extract_stft_bank_from_vram(&dry_vram, nf_l, spf, n_out_l)
        .expect("extract_stft_bank_from_vram failed");
    let filt_frames = vec![
        (vec![0xFFu8; nf_l], vec![0u8; nf_l], vec![0x90u8; nf_l], false),
        (vec![0xFFu8; nf_l], vec![0u8; nf_l], vec![0x90u8; nf_l], false),
        (vec![0xFFu8; nf_l], vec![0u8; nf_l], vec![0x90u8; nf_l], false),
    ];
    let stft_loss_in = MelodicLossInputs {
        ref_handle: &ref_h,
        genomes: &[g_saw, g_dc, g_noise],
        sample_dyns: &[1.0],
        patch_flags: None,
        loss_cfg: LossEvalConfig {
            brightness: 0.0,
            multispeed: 1,
            include_fine_am: false,
            fast_f1_loss: false,
        },
    };
    let an_losses = eng
        .eval_analytic_8580_filter_grid_losses(
            &AnalyticFilterGridInputs {
                dry_bank: &dry_stft,
                dry_indices: &[0i32, 1, 2],
                filter_frames: &filt_frames,
                midi_pitches: &[pitch_mid, pitch_mid, pitch_mid],
                gate_secs: &[Some(gate_long), Some(gate_long), Some(gate_long)],
                n_frames: nf_l,
                peak_norm: false,
            },
            &stft_loss_in,
        )
        .expect("eval_analytic_8580_filter_grid_losses failed");
    let td_losses = eng
        .apply_multi_dry_filter_grid_losses_batch(
            &MultiDryFilterInputs {
                dry_wavs: &[&dry_saw, &dry_dc, &dry_noise],
                dry_indices: &[0i32, 1, 2],
                env_peaks: &[ep_saw, ep_dc, ep_noise],
                trim_f0_per_job: &[false, false, false],
                midi_pitches: &[pitch_mid, pitch_mid, pitch_mid],
                gate_secs: &[Some(gate_long), Some(gate_long), Some(gate_long)],
                filter_frames: &filt_frames,
            },
            &stft_loss_in,
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf_l,
                samples_per_frame: spf,
                n_out_samples: n_out_l,
                peak_norm: true,
            },
        )
        .expect("apply_multi_dry_filter_grid_losses_batch failed");

    assert!(
        an_losses[2] > an_losses[0] + 2.0,
        "Analytic STFT kernel Wiener-Khinchin ACF must strongly penalize 0x81 noise vs tonal saw: noise={:.3}, saw={:.3}",
        an_losses[2],
        an_losses[0]
    );
    assert!(
        an_losses[1] > an_losses[0] + 0.5,
        "Analytic STFT kernel DC offset must penalize extreme asymmetric pulse vs saw: dc={:.3}, saw={:.3}",
        an_losses[1],
        an_losses[0]
    );
    for (idx, label) in [(0, "saw"), (1, "dc_pulse")] {
        let abs_diff = (an_losses[idx] - td_losses[idx]).abs();
        let tol = 0.12 * td_losses[idx].max(1.0) + 0.15;
        assert!(
            abs_diff <= tol,
            "Analytic STFT vs time-domain GPU loss diverged for {label}: analytic={:.4}, td={:.4} (diff={:.4} > tol={:.4})",
            an_losses[idx],
            td_losses[idx],
            abs_diff,
            tol
        );
    }
    // For pure 0x81 noise, time-domain includes random-pitch vibrato/sample-click terms (~100+),
    // while STFT analytic must still preserve strict ordering saw < dc_pulse < noise with huge margin.
    assert!(
        an_losses[2] > an_losses[1] && td_losses[2] > td_losses[1],
        "Both analytic and time-domain GPU must rank noise worse than dc_pulse: an={:?}, td={:?}",
        an_losses,
        td_losses
    );

    // 4. Exercise resid_fp_mix_stft_loss_batch (STFT mix kernel) on tonal vs noise layer mix
    let mut fixed_quiet = g_saw;
    fixed_quiet.sr = 0x16;
    let (fixed_wav, fixed_ep, fixed_rp) =
        renderer.synthesize_genome_with_len_exact_ex_with_peak(&fixed_quiet, pitch_mid, gate_long, 0.25, 1, None, false, true, None, None);
    let fixed_bank = eng
        .render_fixed_wavs_to_stft_bank(&[&fixed_wav], &[fixed_ep], &[fixed_rp], n_out_l, sr)
        .expect("render_fixed_wavs_to_stft_bank failed");
    let lib_bank = eng
        .render_jobs_to_stft_bank(
            &stft_jobs,
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf_l,
                samples_per_frame: spf,
                n_out_samples: n_out_l,
                peak_norm: false,
            },
        )
        .expect("render_jobs_to_stft_bank failed");
    let mixes = vec![
        CrossSidMixSpec { layer_job_idx: 0, fixed_idx: 0, layer_vol: 15, fixed_gain_sum: 0.2, midi_pitch: pitch_mid, gate_sec: Some(gate_long) },
        CrossSidMixSpec { layer_job_idx: 2, fixed_idx: 0, layer_vol: 15, fixed_gain_sum: 0.2, midi_pitch: pitch_mid, gate_sec: Some(gate_long) },
    ];
    let stft_mix_losses = eng
        .eval_stft_mix_losses_batch(
            &lib_bank,
            &fixed_bank,
            &mixes,
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &[g_saw, g_noise],
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
        )
        .expect("eval_stft_mix_losses_batch failed");
    assert!(
        stft_mix_losses[1] > stft_mix_losses[0] + 1.5,
        "STFT mix kernel Wiener-Khinchin ACF must strongly penalize 0x81 noise layer vs tonal saw: noise={:.3}, saw={:.3}",
        stft_mix_losses[1],
        stft_mix_losses[0]
    );
}

#[test]
fn test_stage5b_unnorm_peak_headroom_and_drum_narrowband_gpu_parity() {
    use crate::drums::{compute_drum_audio_features, compute_drum_patch_loss};
    use crate::loss::{compute_audio_features_with_peak, compute_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_stage5b_unnorm_peak_headroom_and_drum_narrowband_gpu_parity") else {
        return;
    };

    let sr = 48_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let gate_sec = 0.50f64;
    let pitch = 45i32;

    // 1. B1: Unnormalized resonant peak (> 1.65) parity between CPU and GPU
    let f_res15 = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0xB0, // LP+BP
        filt_cutoff: 0x38,
        filt_res: 15,
        filt_voice_mask: 0x01,
        ..FilterSpec::default()
    };
    let (g_clean, job_clean, nf) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x41,
        firstwave: 0xFF,
        ad: 0x08,
        sr_adsr: 0xA6,
        pw: 0x0800,
        midi_pitch: pitch,
        gate_sec,
        ring_mod_ratio: 1.0,
        filter: None,
        is_6581: false,
        trim_test_f0: false,
    });
    let (g_boom, job_boom, _) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x41,
        firstwave: 0xFF,
        ad: 0x08,
        sr_adsr: 0xA6,
        pw: 0x0580,
        midi_pitch: pitch,
        gate_sec,
        ring_mod_ratio: 1.0,
        filter: Some(&f_res15),
        is_6581: false,
        trim_test_f0: false,
    });
    let n_out = nf * spf;

    let (w_clean, ep_clean, rp_clean) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
        &g_clean, pitch, gate_sec, 1.0, 1, None, false, true, None, None,
    );
    let (w_boom, ep_boom, rp_boom) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
        &g_boom, pitch, gate_sec, 1.0, 1, Some(&f_res15), false, true, None, None,
    );
    assert!(
        rp_clean < 1.65 && rp_boom > 1.75,
        "Expected clean pulse raw_peak < 1.65 ({rp_clean:.3}) and Res=15 LP+BP raw_peak > 1.75 ({rp_boom:.3})"
    );

    let f_clean_cpu = compute_audio_features_with_peak(&w_clean, sr, pitch, Some(gate_sec), ep_clean, Some(rp_clean), RESID_PATCH_FLAG_IS_REF);
    let f_boom_cpu = compute_audio_features_with_peak(&w_boom, sr, pitch, Some(gate_sec), ep_boom, Some(rp_boom), RESID_PATCH_FLAG_IS_REF);

    let peak_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };
    let gpu_feats = eng
        .render_fused_features_batch(
            &[job_clean.clone(), job_boom.clone()],
            &[pitch, pitch],
            &[Some(gate_sec), Some(gate_sec)],
            None,
            peak_cfg,
        )
        .expect("render_fused_features_batch failed");
    assert!(
        (gpu_feats[0].raw_peak - rp_clean).abs() < 1e-3 && (gpu_feats[1].raw_peak - rp_boom).abs() < 1e-3,
        "GPU raw_peak mismatch: clean=({:.4} vs {:.4}), boom=({:.4} vs {:.4})",
        gpu_feats[0].raw_peak, rp_clean, gpu_feats[1].raw_peak, rp_boom
    );

    // Loss against clean reference: GPU scalar loss must match CPU < 1e-3 and reflect peak_excess
    let ref_h = eng.upload_ref_features(std::slice::from_ref(&f_clean_cpu)).unwrap();
    let peak_loss_in = MelodicLossInputs {
        ref_handle: &ref_h,
        genomes: &[g_clean, g_boom],
        sample_dyns: &[1.0],
        patch_flags: None,
        loss_cfg: LossEvalConfig {
            brightness: 0.0,
            multispeed: 1,
            include_fine_am: false,
            fast_f1_loss: false,
        },
    };
    let gpu_losses = eng
        .render_fused_losses_batch(
            &[job_clean, job_boom],
            &[pitch, pitch],
            &[Some(gate_sec), Some(gate_sec)],
            &peak_loss_in,
            peak_cfg,
        )
        .expect("render_fused_losses_batch failed");
    let cpu_loss_clean = compute_patch_loss(std::slice::from_ref(&f_clean_cpu), std::slice::from_ref(&f_clean_cpu), &g_clean, &[1.0], 0.0);
    let cpu_loss_boom = compute_patch_loss(std::slice::from_ref(&f_clean_cpu), std::slice::from_ref(&f_boom_cpu), &g_boom, &[1.0], 0.0);
    assert!(cpu_loss_clean.abs() < 1e-5 && gpu_losses[0].abs() < 1e-4, "self_loss must stay ~0: cpu={cpu_loss_clean}, gpu={}", gpu_losses[0]);
    assert!((gpu_losses[1] - cpu_loss_boom).abs() < 1e-3, "Res=15 loss CPU/GPU mismatch: cpu={cpu_loss_boom:.5}, gpu={:.5}", gpu_losses[1]);

    // 1b. B1 Cross-SID & STFT Mix GPU parity with peak_norm=true and resonant layer raw_peak > 1.65
    let mut fixed_quiet_g = g_clean;
    fixed_quiet_g.sr = 0x16;
    let (fq_wav, fq_ep, fq_rp) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
        &fixed_quiet_g, pitch, gate_sec, 0.20, 1, None, false, true, None, None,
    );
    let fq_gain = 1.0f32 / 15.0f32;
    let fq_scaled: Vec<f32> = fq_wav.iter().map(|&v| v * fq_gain).collect();
    let fq_weighted_rp = if fq_rp > 1.0 { fq_rp * fq_gain } else { 0.0 };
    let mix_specs = vec![
        CrossSidMixSpec { layer_job_idx: 0, fixed_idx: 0, layer_vol: 15, fixed_gain_sum: fq_gain, midi_pitch: pitch, gate_sec: Some(gate_sec) },
        CrossSidMixSpec { layer_job_idx: 1, fixed_idx: 0, layer_vol: 15, fixed_gain_sum: fq_gain, midi_pitch: pitch, gate_sec: Some(gate_sec) },
    ];
    let (job_clean_m, job_boom_m) = {
        let (_, jc, _) = build_simple_genome_and_job(SimpleJobSpec {
            wave: 0x41,
            firstwave: 0xFF,
            ad: 0x08,
            sr_adsr: 0xA6,
            pw: 0x0800,
            midi_pitch: pitch,
            gate_sec,
            ring_mod_ratio: 1.0,
            filter: None,
            is_6581: false,
            trim_test_f0: false,
        });
        let (_, jb, _) = build_simple_genome_and_job(SimpleJobSpec {
            wave: 0x41,
            firstwave: 0xFF,
            ad: 0x08,
            sr_adsr: 0xA6,
            pw: 0x0580,
            midi_pitch: pitch,
            gate_sec,
            ring_mod_ratio: 1.0,
            filter: Some(&f_res15),
            is_6581: false,
            trim_test_f0: false,
        });
        (jc, jb)
    };
    let expected_boom_mix_rp = rp_boom * (1.0 / (fq_gain + 1.0));
    assert!(expected_boom_mix_rp > 1.65, "Test setup requires weighted mix raw_peak > 1.65, got {expected_boom_mix_rp:.3}");

    // 1b-i: render_cross_sid_layer_mix_features preserves pre-norm raw_peak > 1.65
    let mix_in_pk = CrossSidMixInputs {
        layer_jobs: &[job_clean_m.clone(), job_boom_m.clone()],
        fixed_wavs: &[&fq_scaled],
        fixed_peaks: &[fq_ep],
        fixed_raw_peaks: &[fq_weighted_rp],
        mixes: &mix_specs,
    };
    let mix_feats_gpu = eng
        .render_cross_sid_layer_mix_features(&mix_in_pk, None, peak_cfg)
        .expect("render_cross_sid_layer_mix_features failed");
    assert!(
        (mix_feats_gpu[1].raw_peak - expected_boom_mix_rp).abs() < 5e-3,
        "Cross-SID mix GPU features lost pre-norm raw_peak: gpu={:.4}, expected={:.4}",
        mix_feats_gpu[1].raw_peak, expected_boom_mix_rp
    );

    // 1b-ii: render_cross_sid_layer_mix_losses matches CPU loss (< 1e-3) including peak_excess
    let mix_losses_gpu = eng
        .render_cross_sid_layer_mix_losses(&mix_in_pk, &peak_loss_in, peak_cfg)
        .expect("render_cross_sid_layer_mix_losses failed");
    let (cpu_mix_boom, cpu_mix_pk) = crate::shared_opt::mix_fixed_and_layer_vol_with_peak(&fq_scaled, fq_gain, &w_boom, 15);
    let cpu_mix_rp = cpu_mix_pk.max(fq_weighted_rp / (fq_gain + 1.0)).max(expected_boom_mix_rp);
    let cpu_mix_f = compute_audio_features_with_peak(&cpu_mix_boom, sr, pitch, Some(gate_sec), fq_ep.max(ep_boom), Some(cpu_mix_rp), RESID_PATCH_FLAG_IS_REF);
    let cpu_mix_loss = compute_patch_loss(std::slice::from_ref(&f_clean_cpu), std::slice::from_ref(&cpu_mix_f), &g_boom, &[1.0], 0.0);
    assert!(
        (mix_losses_gpu[1] - cpu_mix_loss).abs() < 2e-3,
        "Cross-SID mix GPU loss mismatch on Res=15 raw_peak > 1.65: gpu={:.5}, cpu={:.5}",
        mix_losses_gpu[1], cpu_mix_loss
    );

    // 1b-iii: eval_stft_mix_losses_batch (peak_norm=true) propagates pre-norm raw_peak > 1.65 into peak_excess
    let lib_bank_pk = eng
        .render_jobs_to_stft_bank(&[job_clean_m, job_boom_m], peak_cfg)
        .expect("render_jobs_to_stft_bank failed");
    assert!(
        (lib_bank_pk.raw_peaks[1] - rp_boom).abs() < 2e-3,
        "VramStftBank raw_peaks[1] mismatch: got={:.4}, expected={:.4}",
        lib_bank_pk.raw_peaks[1], rp_boom
    );
    let mut fixed_bank_pk = eng
        .render_fixed_wavs_to_stft_bank(&[&fq_scaled], &[fq_ep], &[fq_weighted_rp], n_out, sr)
        .expect("render_fixed_wavs_to_stft_bank failed");
    let stft_losses_with_pk = eng
        .eval_stft_mix_losses_batch(&lib_bank_pk, &fixed_bank_pk, &mix_specs, &peak_loss_in)
        .expect("eval_stft_mix_losses_batch (with raw_peak) failed");
    let mut lib_bank_zero_pk = lib_bank_pk;
    lib_bank_zero_pk.raw_peaks = vec![0.0, 0.0];
    fixed_bank_pk.raw_peaks = vec![0.0];
    let stft_losses_without_pk = eng
        .eval_stft_mix_losses_batch(&lib_bank_zero_pk, &fixed_bank_pk, &mix_specs, &peak_loss_in)
        .expect("eval_stft_mix_losses_batch (without raw_peak) failed");
    assert!(
        stft_losses_with_pk[1] > stft_losses_without_pk[1] + 0.01,
        "STFT mix loss must apply peak_excess when pre-norm raw_peak > 1.65: with_pk={:.5}, without_pk={:.5}",
        stft_losses_with_pk[1], stft_losses_without_pk[1]
    );

    // 2. B3: Drum narrowband-tone excess parity on CPU and GPU (broadband hi-hat ref vs tonal triangle beep)
    let drum_gate = 0.14f64;
    let drum_n_out = (sr as f64 * 0.40) as usize;
    let mut ref_hh = vec![0.0f32; drum_n_out];
    let mut rng_state = 0x1234_5678_9ABC_DEF0u64;
    for (i, s) in ref_hh.iter_mut().enumerate() {
        rng_state = rng_state.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        let u = ((rng_state >> 33) as f32 / (u32::MAX as f32 * 0.5)) - 1.0;
        let t = i as f32 / sr as f32;
        let env = (-t / 0.09).exp();
        *s = u * env * 0.85;
    }
    let ref_drum_f = compute_drum_audio_features(&ref_hh, sr);
    assert!(ref_drum_f.flatness_body > 0.25, "Broadband hi-hat ref should have flatness_body > 0.25, got {:.4}", ref_drum_f.flatness_body);
    let self_drum_l = compute_drum_patch_loss(&ref_drum_f, &ref_drum_f, None);
    assert!(self_drum_l.abs() < 1e-5, "Drum self_loss(x, x) must be 0, got {self_drum_l}");

    let (g_noise_hh, job_noise_hh, nf_d) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x81,
        firstwave: 0xFF,
        ad: 0x05,
        sr_adsr: 0x05,
        pw: 0x0800,
        midi_pitch: 84,
        gate_sec: drum_gate,
        ring_mod_ratio: 1.0,
        filter: None,
        is_6581: false,
        trim_test_f0: false,
    });
    let (g_beep_hh, job_beep_hh, _) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x11,
        firstwave: 0xFF,
        ad: 0x05,
        sr_adsr: 0x05,
        pw: 0x0800,
        midi_pitch: 84,
        gate_sec: drum_gate,
        ring_mod_ratio: 1.0,
        filter: None,
        is_6581: false,
        trim_test_f0: false,
    });
    let (w_d_noise, _) = renderer.synthesize_genome_with_len_exact_ex(&g_noise_hh, 84, drum_gate, 1.0, 1, None, false, true, None, Some(0.40));
    let (w_d_beep, _) = renderer.synthesize_genome_with_len_exact_ex(&g_beep_hh, 84, drum_gate, 1.0, 1, None, false, true, None, Some(0.40));
    let n_common_d = w_d_noise.len().min(w_d_beep.len()).min(drum_n_out);
    let ref_drum_h = eng.upload_drum_ref_features(std::slice::from_ref(&ref_drum_f), sr, n_common_d).unwrap();
    let gpu_drum_l = eng
        .render_fused_drum_losses_batch(
            &[job_noise_hh, job_beep_hh],
            &ref_drum_h,
            &[], // acoustic-only narrowband penalty must work even without cand_genome!
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: nf_d,
                samples_per_frame: spf,
                n_out_samples: n_common_d,
                peak_norm: true,
            },
        )
        .expect("render_fused_drum_losses_batch failed");
    let cpu_d_noise = compute_drum_patch_loss(&ref_drum_f, &compute_drum_audio_features(&w_d_noise[..n_common_d], sr), None);
    let cpu_d_beep = compute_drum_patch_loss(&ref_drum_f, &compute_drum_audio_features(&w_d_beep[..n_common_d], sr), None);
    assert!(
        (gpu_drum_l[0] - cpu_d_noise).abs() < 1e-2 && (gpu_drum_l[1] - cpu_d_beep).abs() < 1e-2,
        "Drum narrowband CPU/GPU mismatch: noise=({:.4} vs {:.4}), beep=({:.4} vs {:.4})",
        gpu_drum_l[0], cpu_d_noise, gpu_drum_l[1], cpu_d_beep
    );
    assert!(
        cpu_d_beep > cpu_d_noise + 1.5 && gpu_drum_l[1] > gpu_drum_l[0] + 1.5,
        "Broadband hi-hat must strongly penalize tonal triangle beep: cpu(beep={cpu_d_beep:.3} vs noise={cpu_d_noise:.3}), gpu=({:.3} vs {:.3})",
        gpu_drum_l[1], gpu_drum_l[0]
    );
}

#[test]
fn test_sustained_tail_collapse_gpu_parity() {
    use crate::loss::{compute_audio_features_with_peak, compute_patch_loss};
    let sr = 48_000u32;
    let gate_sec = 0.85f64;
    let pitch = 65i32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;

    let make_g = |ad: u8, sr_b: u8| -> SidGenome {
        let mut g = SidGenome {
            ad,
            sr: sr_b,
            wt_len: 1,
            ..SidGenome::default()
        };
        g.wt_wave[0] = 0x21;
        g
    };
    let g_sust = make_g(0x0C, 0x73);
    let g_near = make_g(0x0C, 0x63);
    let g_dead = make_g(0x1A, 0x02);
    let g_sil  = make_g(0x16, 0x02);
    let genomes = [g_sust, g_near, g_dead, g_sil];

    let (w_ref, ep_ref, rp_ref) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
        &g_sust, pitch, gate_sec, 1.0, 1, None, true, true, None, None,
    );
    let f_ref = compute_audio_features_with_peak(&w_ref, sr, pitch, Some(gate_sec), ep_ref, Some(rp_ref), RESID_PATCH_FLAG_IS_REF);

    let mut jobs = Vec::with_capacity(genomes.len());
    let mut cpu_losses = Vec::with_capacity(genomes.len());
    let mut nf_common = 0usize;
    for g in &genomes {
        let vf = renderer.build_voice_frames(g, pitch, gate_sec, 1.0, 1, true, None, 0.0);
        nf_common = vf.n_frames;
        let (w, ep, rp) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            g, pitch, gate_sec, 1.0, 1, None, true, true, None, None,
        );
        let f = compute_audio_features_with_peak(&w, sr, pitch, Some(gate_sec), ep, Some(rp), 0);
        cpu_losses.push(compute_patch_loss(std::slice::from_ref(&f_ref), &[f], g, &[1.0], 0.0));
        jobs.push(GpuNoteJob {
            frame_ctrl: vf.frame_ctrl,
            frame_freq: vf.frame_freq,
            frame_pw: vf.frame_pw,
            frame_ad: vf.frame_ad,
            frame_sr: vf.frame_sr,
            frame_cut: vec![0xFF; nf_common],
            frame_res: vec![0; nf_common],
            frame_fmode: vec![0x90; nf_common],
            voice_is_filtered: false,
            trim_test_f0: vf.has_test_f0,
            ring_mod_ratio: g.ring_mod_ratio,
            mod_ratio_end: g.mod_ratio_end,
            mod_sweep_ticks: g.mod_sweep_ticks,
        });
    }

    // CPU sustained-tail-collapse penalty checks always run regardless of CUDA availability.
    let (self_loss, near_loss, dead_loss, sil_loss) =
        (cpu_losses[0], cpu_losses[1], cpu_losses[2], cpu_losses[3]);
    assert!(self_loss.abs() < 1e-5, "self_loss must stay 0, got {self_loss}");
    assert!(near_loss < 0.05, "minor S=7->S=6 sustain change must stay gentle, got {near_loss}");
    assert!(
        dead_loss > 1.00 && dead_loss > near_loss * 25.0,
        "S=0 collapsing tail against 0.85s sustained ref must incur strong loss (got {dead_loss}, near {near_loss})"
    );
    assert!(
        sil_loss > dead_loss + 1.0,
        "early-silence D=6/S=0 patch must score far worse than D=10/S=0 (got {sil_loss}, dead {dead_loss})"
    );

    let Some(eng) = require_cuda_engine_or_skip("test_sustained_tail_collapse_gpu_parity") else {
        return;
    };
    let ref_h = eng.upload_ref_features(&[f_ref]).expect("upload_ref_features failed");
    let n_out = nf_common * spf;
    let pitches = vec![pitch; genomes.len()];
    let gates = vec![Some(gate_sec); genomes.len()];

    let tail_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf_common,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };
    let tail_loss_in = MelodicLossInputs {
        ref_handle: &ref_h,
        genomes: &genomes,
        sample_dyns: &[1.0],
        patch_flags: None,
        loss_cfg: LossEvalConfig {
            brightness: 0.0,
            multispeed: 1,
            include_fine_am: false,
            fast_f1_loss: false,
        },
    };
    // 1. Time-domain fused kernel (resid_fp_eval_loss_batch)
    let gpu_td = eng
        .render_fused_losses_batch(&jobs, &pitches, &gates, &tail_loss_in, tail_cfg)
        .expect("render_fused_losses_batch failed");

    // 2. Analytic STFT kernel (stft_eval_finalize_loss)
    let dry_vram = eng
        .render_dry_batch_to_vram(&jobs, FusedBatchConfig { peak_norm: false, ..tail_cfg })
        .expect("render_dry_batch_to_vram failed");
    let dry_stft = eng
        .extract_stft_bank_from_vram(&dry_vram, nf_common, spf, n_out)
        .expect("extract_stft_bank_from_vram failed");
    let filt_frames = vec![(vec![0xFFu8; nf_common], vec![0u8; nf_common], vec![0x90u8; nf_common], false); genomes.len()];
    let gpu_stft = eng
        .eval_analytic_8580_filter_grid_losses(
            &AnalyticFilterGridInputs {
                dry_bank: &dry_stft,
                dry_indices: &[0i32, 1, 2, 3],
                filter_frames: &filt_frames,
                midi_pitches: &pitches,
                gate_secs: &gates,
                n_frames: nf_common,
                peak_norm: true,
            },
            &tail_loss_in,
        )
        .expect("eval_analytic_8580_filter_grid_losses failed");

    for (i, label) in ["sust_self", "near_s6", "dead_s0_d10", "sil_s0_d6"].iter().enumerate() {
        let diff_td = (gpu_td[i] - cpu_losses[i]).abs();
        assert!(
            diff_td < 1e-4,
            "tail_collapse TD GPU/CPU parity mismatch [{label}]: cpu={:.6} gpu={:.6} diff={diff_td:.2e}",
            cpu_losses[i], gpu_td[i]
        );
    }
    assert!(gpu_td[2] > 1.0 && gpu_td[3] > gpu_td[2] + 1.0);
    // Analytic STFT uses Hann-windowed Parseval RMS (shifting p95 on steep S=0 decays) as a screening
    // approximation; verify tight self/near parity and strong monotonic collapse penalty.
    assert!(gpu_stft[0] < 0.08 && gpu_stft[1] < 0.10, "STFT self/near too high: {:?}", gpu_stft);
    assert!(
        gpu_stft[2] > 0.70 && gpu_stft[2] > gpu_stft[1] * 10.0 && gpu_stft[3] > gpu_stft[2] + 5.0,
        "STFT must preserve strong tail-collapse penalty ordering: {:?}",
        gpu_stft
    );
}

#[test]
fn test_spread_pen_multi_sample_gpu_parity() {
    use crate::loss::{compute_audio_features_with_peak, compute_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_spread_pen_multi_sample_gpu_parity") else {
        return;
    };

    let sr = 24_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let gate_sec = 0.35f64;
    let pitches = [48i32, 60, 72];
    let gate_secs: [Option<f64>; 3] = [Some(gate_sec), Some(0.28), Some(0.45)];
    let weights = [0.6f32, 1.0, 0.8];

    let mut g_ref = SidGenome {
        ad: 0x0C,
        sr: 0x94,
        wt_len: 1,
        ..SidGenome::default()
    };
    g_ref.wt_wave[0] = 0x21; // clean sawtooth

    let mut g_bad = g_ref;
    g_bad.wt_wave[0] = 0x41;
    g_bad.pt_init = 0x0080;

    let max_gate_sec = gate_secs.iter().filter_map(|&g| g).fold(0.0f64, f64::max);
    let min_total_sec = Some(max_gate_sec + 0.45);
    let mut ref_feats = Vec::with_capacity(pitches.len());
    let mut cand_feats = Vec::with_capacity(pitches.len());
    let mut jobs = Vec::with_capacity(pitches.len());
    let mut max_nf = 0usize;
    let mut single_note_losses = Vec::with_capacity(pitches.len());
    let mut dur_weights = Vec::with_capacity(pitches.len());

    for (si, &p) in pitches.iter().enumerate() {
        let gs = gate_secs[si].unwrap();
        // One candidate genome (g_bad) for all pitches; the reference equals the candidate at 48/60 (~0 loss)
        // and is a saw at 72 (large loss), yielding a real cross-pitch max-vs-mean spread.
        let g_refp = if p == 72 { g_ref } else { g_bad };
        let (wr, epr, rpr) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            &g_refp, p, gs, 1.0, 1, None, true, true, min_total_sec, None,
        );
        let fr = compute_audio_features_with_peak(&wr, sr, p, Some(gs), epr, Some(rpr), RESID_PATCH_FLAG_IS_REF);
        dur_weights.push(((fr.gate_frames as f64 / 25.0).clamp(0.4, 3.0)).sqrt());
        ref_feats.push(fr.clone());

        let (wc, epc, rpc) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            &g_bad, p, gs, 1.0, 1, None, true, true, min_total_sec, None,
        );
        let fc = compute_audio_features_with_peak(&wc, sr, p, Some(gs), epc, Some(rpc), 0);
        let l1 = compute_patch_loss(std::slice::from_ref(&fr), std::slice::from_ref(&fc), &g_bad, &[weights[si]], 0.0);
        single_note_losses.push(l1);
        cand_feats.push(fc);

        let vf = renderer.build_voice_frames(&g_bad, p, gs, 1.0, 1, true, min_total_sec, 0.0);
        if vf.n_frames > max_nf {
            max_nf = vf.n_frames;
        }
        let nf = vf.n_frames;
        jobs.push(GpuNoteJob {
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
            ring_mod_ratio: g_bad.ring_mod_ratio,
            mod_ratio_end: g_bad.mod_ratio_end,
            mod_sweep_ticks: g_bad.mod_sweep_ticks,
        });
    }

    let cpu_multi = compute_patch_loss(&ref_feats, &cand_feats, &g_bad, &weights, 0.0);
    let weighted_mean = single_note_losses
        .iter()
        .zip(dur_weights.iter())
        .map(|(&l, &dw)| (l as f64) * dw)
        .sum::<f64>()
        / dur_weights.iter().sum::<f64>();
    assert!(
        (cpu_multi as f64) > weighted_mean + 0.01,
        "Expected spread_pen to activate across multi-pitch samples: cpu_multi={cpu_multi:.5}, weighted_mean={weighted_mean:.5}"
    );

    // Exercise the real GPU multi-sample batch path (n_samples = 3, heterogeneous gates & weights,
    // append_loss_jobs_for_candidates, CUDA out_weights, and reduce_note_losses_to_candidates).
    let ref_h = eng.upload_ref_features(&ref_feats).expect("upload_ref_features failed");
    let gpu_losses = eng
        .render_fused_losses_batch(
            &jobs,
            &pitches,
            &gate_secs,
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &[g_bad],
                sample_dyns: &weights,
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: max_nf,
                samples_per_frame: spf,
                n_out_samples: max_nf * spf,
                peak_norm: true,
            },
        )
        .expect("render_fused_losses_batch (multi-sample) failed");
    assert_eq!(gpu_losses.len(), 1);
    let diff_multi = (gpu_losses[0] - cpu_multi).abs();
    println!(
        "spread_pen multi-sample parity: cpu={cpu_multi:.6} gpu={:.6} weighted_mean={weighted_mean:.6} diff={diff_multi:.2e}",
        gpu_losses[0]
    );
    assert!(
        diff_multi < 1e-3,
        "spread_pen multi-sample GPU/CPU parity mismatch: cpu={cpu_multi:.6} gpu={:.6} diff={diff_multi:.2e}",
        gpu_losses[0]
    );
}

#[test]
fn test_tri_rm_ring_mod_ratio_gpu_cpu_parity() {
    use crate::loss::{compute_audio_features_with_peak, compute_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_tri_rm_ring_mod_ratio_gpu_cpu_parity") else {
        return;
    };
    let sr = 22050u32;
    let renderer = crate::sid_model::FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let pitch = 60i32;
    let gate_sec = 0.45f64;
    let ratios = [1.414f32, 1.5, 2.0, 2.756];

    let mut genomes = Vec::with_capacity(ratios.len());
    let mut jobs = Vec::with_capacity(ratios.len());
    let mut cpu_feats = Vec::with_capacity(ratios.len());
    let mut max_nf = 0usize;
    for &ratio in &ratios {
        let mut g = SidGenome {
            ad: 0x05,
            sr: 0xA6,
            gatetimer: 2,
            firstwave: 0xFF,
            pt_init: 0x0400,
            wt_len: 1,
            ..SidGenome::default()
        };
        g.wt_wave[0] = 0x15;
        g.wt_note[0] = 0x00;
        g.ring_mod_ratio = ratio;
        let vf = renderer.build_voice_frames_ex(&g, pitch, gate_sec, 1.0, 1, true, None, None, 0.0);
        let (wav, ep, rp) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            &g, pitch, gate_sec, 1.0, 1, None, true, false, None, None,
        );
        let nf = vf.n_frames.max(1);
        max_nf = max_nf.max(nf);
        cpu_feats.push(compute_audio_features_with_peak(&wav, sr, pitch, Some(gate_sec), ep, Some(rp), 0));
        jobs.push(GpuNoteJob {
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
            ring_mod_ratio: ratio,
            mod_ratio_end: 0.0,
            mod_sweep_ticks: 0,
        });
        genomes.push(g);
    }

    let n_out = max_nf * spf;
    let rm_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: false,
        n_frames: max_nf,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };
    let (gpu_wavs, gpu_eps, gpu_rps) = eng
        .render_fused_batch(&jobs, rm_cfg)
        .expect("render_fused_batch (tri_rm) failed");

    let ref_h = eng.upload_ref_features(&cpu_feats[..1]).expect("upload_ref_features failed");
    let gpu_losses = eng
        .render_fused_losses_batch(
            &jobs,
            &[pitch; 4],
            &[Some(gate_sec); 4],
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &genomes,
                sample_dyns: &[1.0f32],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
            rm_cfg,
        )
        .expect("render_fused_losses_batch (tri_rm) failed");

    for (i, &ratio) in ratios.iter().enumerate() {
        let g_feat = compute_audio_features_with_peak(
            &gpu_wavs[i], sr, pitch, Some(gate_sec), gpu_eps[i], Some(gpu_rps[i]), 0,
        );
        let cpu_l = compute_patch_loss(&cpu_feats[..1], &[cpu_feats[i].clone()], &genomes[i], &[1.0], 0.0);
        let g_cpu_l = compute_patch_loss(&cpu_feats[..1], &[g_feat], &genomes[i], &[1.0], 0.0);
        let diff_wav_feat = (g_cpu_l - cpu_l).abs();
        let diff_gpu_loss = (gpu_losses[i] - cpu_l).abs();
        println!(
            "tri_rm ratio={ratio:.3}: cpu={cpu_l:.5} gpu_wav={g_cpu_l:.5} gpu_loss={:.5} diff_w={diff_wav_feat:.2e} diff_l={diff_gpu_loss:.2e}",
            gpu_losses[i]
        );
        assert!(
            diff_wav_feat < 1e-3 && diff_gpu_loss < 1e-3,
            "tri_rm ratio={ratio:.3} parity mismatch: cpu={cpu_l:.5} gpu_wav={g_cpu_l:.5} gpu_loss={:.5}",
            gpu_losses[i]
        );
    }
    // Distinct non-default ring_mod_ratio values must yield non-trivial distinct waveforms/losses vs 1.414.
    assert!(
        gpu_losses[1..].iter().any(|&l| (l - gpu_losses[0]).abs() > 1e-2),
        "Expected ring_mod_ratio to audibly change 0x15 Triangle-RingMod loss: {gpu_losses:?}"
    );
}

#[test]
fn test_mod_sweep_ringmod_and_hardsync_gpu_cpu_parity() {
    use crate::loss::{compute_audio_features_with_peak, compute_patch_loss};
    let Some(eng) = require_cuda_engine_or_skip("test_mod_sweep_ringmod_and_hardsync_gpu_cpu_parity") else {
        return;
    };
    let sr = 24000u32;
    let renderer = crate::sid_model::FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let pitch = 60i32;
    let gate_sec = 0.35f64;

    // (label, wave, ring_mod_ratio, mod_ratio_end, mod_sweep_ticks)
    let cases: [(&str, u8, f32, f32, u8); 7] = [
        ("rm_static", 0x15, 2.0, 0.0, 0),
        ("rm_swept_down", 0x15, 2.0, 0.75, 10),
        ("rm_ticks0_fallback", 0x15, 2.0, 0.75, 0),
        ("rm_end0_fallback", 0x15, 2.0, 0.005, 10),
        ("rm_start0_swept", 0x15, 0.0, 2.5, 12),
        ("sync_static", 0x53, 1.5, 0.0, 0),
        ("sync_swept_up", 0x53, 1.5, 3.25, 14),
    ];

    let mut genomes = Vec::with_capacity(cases.len());
    let mut jobs = Vec::with_capacity(cases.len());
    let mut cpu_wavs = Vec::with_capacity(cases.len());
    let mut cpu_feats = Vec::with_capacity(cases.len());
    let mut max_nf = 0usize;
    for &(_label, wave, rm_start, rm_end, sweep_ticks) in &cases {
        let mut g = SidGenome {
            ad: 0x05,
            sr: 0xA6,
            gatetimer: 2,
            firstwave: 0xFF,
            pt_init: 0x0400,
            wt_len: 1,
            ring_mod_ratio: rm_start,
            mod_ratio_end: rm_end,
            mod_sweep_ticks: sweep_ticks,
            ..SidGenome::default()
        };
        g.wt_wave[0] = wave;
        g.wt_note[0] = 0x00;
        let vf = renderer.build_voice_frames_ex(&g, pitch, gate_sec, 1.0, 1, true, None, None, 0.0);
        let (wav, ep, rp) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            &g, pitch, gate_sec, 1.0, 1, None, true, false, None, None,
        );
        let nf = vf.n_frames.max(1);
        max_nf = max_nf.max(nf);
        cpu_feats.push(compute_audio_features_with_peak(&wav, sr, pitch, Some(gate_sec), ep, Some(rp), 0));
        cpu_wavs.push(wav);
        jobs.push(GpuNoteJob {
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
        });
        genomes.push(g);
    }

    let n_out = max_nf * spf;
    let cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: false,
        n_frames: max_nf,
        samples_per_frame: spf,
        n_out_samples: n_out,
        peak_norm: true,
    };
    let (gpu_wavs, gpu_eps, gpu_rps) = eng
        .render_fused_batch(&jobs, cfg)
        .expect("render_fused_batch (mod_sweep) failed");

    let ref_h = eng.upload_ref_features(&cpu_feats[..1]).expect("upload_ref_features failed");
    let gpu_losses = eng
        .render_fused_losses_batch(
            &jobs,
            &vec![pitch; cases.len()],
            &vec![Some(gate_sec); cases.len()],
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &genomes,
                sample_dyns: &[1.0f32],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
            cfg,
        )
        .expect("render_fused_losses_batch (mod_sweep) failed");

    let pearson = |a: &[f32], b: &[f32]| -> f64 {
        let n = a.len().min(b.len());
        let ma = a[..n].iter().map(|&x| x as f64).sum::<f64>() / n as f64;
        let mb = b[..n].iter().map(|&x| x as f64).sum::<f64>() / n as f64;
        let (mut num, mut da, mut db) = (0.0, 0.0, 0.0);
        for i in 0..n {
            let xa = a[i] as f64 - ma;
            let xb = b[i] as f64 - mb;
            num += xa * xb;
            da += xa * xa;
            db += xb * xb;
        }
        if da <= 0.0 || db <= 0.0 { 0.0 } else { num / (da * db).sqrt() }
    };

    for (i, &(label, ..)) in cases.iter().enumerate() {
        let r = pearson(&gpu_wavs[i], &cpu_wavs[i]);
        let max_err = max_abs_diff(&gpu_wavs[i], &cpu_wavs[i]);
        let g_feat = compute_audio_features_with_peak(
            &gpu_wavs[i], sr, pitch, Some(gate_sec), gpu_eps[i], Some(gpu_rps[i]), 0,
        );
        let cpu_l = compute_patch_loss(&cpu_feats[..1], &[cpu_feats[i].clone()], &genomes[i], &[1.0], 0.0);
        let g_cpu_l = compute_patch_loss(&cpu_feats[..1], &[g_feat], &genomes[i], &[1.0], 0.0);
        let wav_loss_diff = (g_cpu_l - cpu_l).abs();
        let gpu_loss_diff = (gpu_losses[i] - cpu_l).abs();
        let tol = 1e-3 * cpu_l.abs().max(1.0);
        println!(
            "mod_sweep[{label}]: r={r:.6} max_err={max_err:.2e} cpu_l={cpu_l:.5} gpu_wav_l={g_cpu_l:.5} gpu_l={:.5} diff_w={wav_loss_diff:.2e} diff_l={gpu_loss_diff:.2e}",
            gpu_losses[i]
        );
        assert!(r >= 0.9999, "mod_sweep[{label}] waveform pearson_r={r:.6} < 0.9999");
        assert!(max_err < 1e-4, "mod_sweep[{label}] waveform max_err={max_err:.2e} >= 1e-4");
        assert!(wav_loss_diff < 1e-3, "mod_sweep[{label}] gpu_wav loss diff={wav_loss_diff:.2e} >= 1e-3");
        assert!(gpu_loss_diff < tol, "mod_sweep[{label}] gpu loss diff={gpu_loss_diff:.2e} >= {tol:.2e}");
    }

    // Swept patches must differ from their static counterparts, while fallback cases must match static.
    assert!(pearson(&gpu_wavs[0], &gpu_wavs[1]) < 0.99, "rm_swept_down must differ from rm_static");
    assert!(pearson(&gpu_wavs[0], &gpu_wavs[2]) >= 0.999999, "rm_ticks0_fallback must match rm_static");
    assert!(pearson(&gpu_wavs[0], &gpu_wavs[3]) >= 0.999999, "rm_end0_fallback must match rm_static");
    assert!(pearson(&gpu_wavs[5], &gpu_wavs[6]) < 0.99, "sync_swept_up must differ from sync_static");

    // Also verify dry VRAM batch path (used by same_chip / variants) executes the sweep identically.
    let dry_buf = eng
        .render_dry_batch_to_vram(
            &jobs,
            FusedBatchConfig {
                peak_norm: false,
                ..cfg
            },
        )
        .expect("render_dry_batch_to_vram (mod_sweep) failed");
    let mut gpu_dry_all = vec![0.0f32; cases.len() * dry_buf.n_dry_samples];
    unsafe {
        eng.api
            .check("cuCtxSetCurrent", (eng.api.cu_ctx_set_current)(eng.ctx))
            .expect("cuCtxSetCurrent failed");
        eng.api
            .check(
                "cuMemcpyDtoH(dry_buf)",
                (eng.api.cu_memcpy_dtoh)(
                    gpu_dry_all.as_mut_ptr() as *mut std::ffi::c_void,
                    dry_buf.d_dry,
                    gpu_dry_all.len() * std::mem::size_of::<f32>(),
                ),
            )
            .expect("cuMemcpyDtoH(dry_buf) failed");
    }
    let nd = dry_buf.n_dry_samples;
    for (i, &(label, ..)) in cases.iter().enumerate() {
        let (cpu_dry, _, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            &genomes[i], pitch, gate_sec, 1.0, 1, false, 0.0, false, None,
        );
        let g_slice = &gpu_dry_all[i * nd..(i + 1) * nd];
        let r = pearson(g_slice, &cpu_dry);
        assert!(r >= 0.9999, "dry_vram mod_sweep[{label}] pearson_r={r:.6} < 0.9999");
    }
}

#[test]
fn test_vram_ref_lru_eviction_and_idle_release() {
    use crate::loss::compute_audio_features_with_peak;
    let Some(eng) = require_cuda_engine_exclusive_or_skip("test_vram_ref_lru_eviction_and_idle_release") else {
        return;
    };

    // 1. Deterministic LRU eviction unit check on an isolated RefCaches instance (immune to global singletons)
    {
        let mut local = RefCaches::new();
        let dummy_feats = std::sync::Arc::new(vec![crate::loss::compute_audio_features(&[], 24_000, 60, None, 1.0)]);
        let make_slot = |hash: u64, seq: u64| RefSlotEntry {
            hash,
            buf: std::sync::Arc::new(eng.alloc.alloc_owned(64, None).expect("alloc_owned failed")),
            len: 1,
            last_used_seq: seq,
            feats: std::sync::Arc::clone(&dummy_feats),
        };
        let slot0 = make_slot(1000, local.next_seq());
        let held_buf = std::sync::Arc::clone(&slot0.buf);
        let held_ptr = held_buf.ptr;
        local.ref_slots.push(slot0);
        for i in 1..=85u64 {
            let seq = local.next_seq();
            local.ref_slots.push(make_slot(1000 + i, seq));
            local.evict_unreferenced_lru(64, 64);
        }
        assert!(
            local.ref_slots.len() <= 65,
            "Expected isolated LRU eviction to bound ref cache <= 65, got {}",
            local.ref_slots.len()
        );
        assert!(
            local.ref_slots.iter().any(|s| s.buf.ptr == held_ptr),
            "Held ref #0 must not be evicted while Arc strong_count > 1"
        );
        drop(held_buf);
        local.evict_unreferenced_lru(0, 0);
        assert_eq!(local.ref_slots.len(), 0, "Expected evict_unreferenced_lru(0, 0) to clear all entries");
    }

    // 2. Live GLOBAL_CUDA_ENGINE smoke test for upload_ref_features, VramDryBuffer/VramStftBank, and release_idle_vram
    let sr = 24_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let pitch = 60i32;
    let gate_sec = 0.20f64;

    let mut g = SidGenome {
        ad: 0x19,
        sr: 0xA8,
        wt_len: 1,
        ..SidGenome::default()
    };
    g.wt_wave[0] = 0x21;
    let vf = renderer.build_voice_frames(&g, pitch, gate_sec, 1.0, 1, true, Some(gate_sec + 0.30), 0.0);
    let nf = vf.n_frames;
    let (wav, ep, rpr) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
        &g, pitch, gate_sec, 1.0, 1, None, true, true, Some(gate_sec + 0.30), None,
    );
    let base_feat = compute_audio_features_with_peak(&wav, sr, pitch, Some(gate_sec), ep, Some(rpr), RESID_PATCH_FLAG_IS_REF);

    eng.release_idle_vram();
    let mem_before = eng.alloc.query_mem_info();

    // Hold ref #0 alive while inserting 85 distinct refs (well beyond the 64-entry soft LRU set).
    // Track Weak<OwnedGpuBuf> identities (not raw CUdeviceptr addresses, which CUDA can reuse after free).
    let mut f0 = base_feat.clone();
    f0.rms[0] = 0.01;
    f0.rms[1] = 98_765.43;
    let h0 = eng.upload_ref_features(&[f0]).expect("upload h0 failed");
    let h0_ptr = h0.d_ptr;
    let mut our_weak_bufs: Vec<std::sync::Weak<OwnedGpuBuf>> = Vec::with_capacity(86);
    {
        let rc = eng.refs.lock().unwrap();
        if let Some(s) = rc.ref_slots.iter().find(|s| s.buf.ptr == h0_ptr) {
            our_weak_bufs.push(std::sync::Arc::downgrade(&s.buf));
        }
    }

    for i in 1..=85u32 {
        let mut fi = base_feat.clone();
        fi.rms[0] = 0.01 + i as f32 * 0.001;
        fi.rms[1] = 98_765.43;
        let hi = eng.upload_ref_features(&[fi]).expect("upload hi failed");
        let hi_ptr = hi.d_ptr;
        let rc = eng.refs.lock().unwrap();
        if let Some(s) = rc.ref_slots.iter().find(|s| s.buf.ptr == hi_ptr) {
            our_weak_bufs.push(std::sync::Arc::downgrade(&s.buf));
        }
    }

    // Cache must bound unreferenced entries instead of accumulating retired buffers.
    let mid_our_unreferenced = our_weak_bufs
        .iter()
        .filter(|w| w.upgrade().is_some_and(|b| std::sync::Arc::strong_count(&b) == 2))
        .count();
    assert!(
        mid_our_unreferenced <= 64,
        "Expected LRU eviction to bound unreferenced melodic refs <= 64, got {mid_our_unreferenced}"
    );

    // Handle #0 must remain alive and produce a valid finite GPU loss despite 85 subsequent uploads.
    let job = GpuNoteJob {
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
    let vram_cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf,
        samples_per_frame: spf,
        n_out_samples: nf * spf,
        peak_norm: true,
    };
    let loss_h0 = eng
        .render_fused_losses_batch(
            std::slice::from_ref(&job),
            &[pitch],
            &[Some(gate_sec)],
            &MelodicLossInputs {
                ref_handle: &h0,
                genomes: std::slice::from_ref(&g),
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
            vram_cfg,
        )
        .expect("loss using surviving h0 failed");
    assert!(loss_h0[0].is_finite(), "Surviving h0 loss must be finite: {loss_h0:?}");
    assert_eq!(h0.d_ptr, h0_ptr);

    // Exercise pooled VramDryBuffer + VramStftBank allocate & immediate RAII Drop.
    let dry = eng
        .render_dry_batch_to_vram(&[job], FusedBatchConfig { peak_norm: false, ..vram_cfg })
        .expect("render_dry_batch_to_vram failed");
    let stft = eng
        .extract_stft_bank_from_vram(&dry, nf, spf, nf * spf)
        .expect("extract_stft_bank_from_vram failed");
    drop(stft);
    drop(dry);
    drop(h0);

    eng.release_idle_vram();
    let after_our_cached = our_weak_bufs
        .iter()
        .filter(|w| w.upgrade().is_some())
        .count();
    assert_eq!(
        after_our_cached, 0,
        "Expected release_idle_vram to evict all 86 test refs, got {after_our_cached}"
    );

    if let (Some((free_before, _)), Some((free_after, _))) = (mem_before, eng.alloc.query_mem_info()) {
        let delta_mb = (free_before as i64 - free_after as i64) as f64 / (1024.0 * 1024.0);
        eprintln!(
            "VRAM lifecycle test PASS: mid_our_unreferenced={mid_our_unreferenced}, after_our_cached={after_our_cached}, net_vram_delta={delta_mb:+.2} MiB (pool_supported={})",
            eng.alloc.supports_stream_pool()
        );
        assert!(
            delta_mb < 64.0,
            "Expected VRAM to return near baseline after release_idle_vram, delta={delta_mb:+.2} MiB"
        );
    }
}

#[test]
fn test_sustained_decay_extrapolation_and_gpu_parity() {
    use crate::loss::{
        compute_audio_features_with_peak, compute_patch_loss,
        compute_sustained_decay_extrapolation_penalty,
    };

    let sr = 24_000u32;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let spf = renderer.samples_per_frame;
    let pitch = 52i32; // E3 (Monkey Island cello range)
    let gate_sec = 2.50f64;

    // Steady bowed-like reference (sustained sawtooth S=15).
    let mut g_ref = SidGenome {
        ad: 0x9F,
        sr: 0xF8,
        wt_len: 1,
        ..SidGenome::default()
    };
    g_ref.wt_wave[0] = 0x21;
    let (wr, epr, rpr) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
        &g_ref, pitch, gate_sec, 1.0, 1, None, true, true, Some(gate_sec + 0.30), None,
    );
    let ref_steady = compute_audio_features_with_peak(
        &wr, sr, pitch, Some(gate_sec), epr, Some(rpr), RESID_PATCH_FLAG_IS_REF,
    );

    // 1. Real S=15 => zero extrapolation penalty.
    let p_s15 = compute_sustained_decay_extrapolation_penalty(&ref_steady, &g_ref);
    assert_eq!(p_s15, 0.0, "S=15 must have zero extrapolation penalty, got {p_s15}");

    // 2. Fake-sustained S=0, D=14 (15s decay) => strong penalty.
    let mut g_s0_d14 = g_ref;
    g_s0_d14.ad = 0x9E;
    g_s0_d14.sr = 0x08;
    let p_s0 = compute_sustained_decay_extrapolation_penalty(&ref_steady, &g_s0_d14);
    assert!(p_s0 > 0.40, "S=0 D=14 on steady 2.5s ref must be strongly penalized, got {p_s0}");

    // 3. Header S=15 overridden by WT 0xF6:08 (like Monkey Island #0B) => strong penalty.
    let mut g_f6_s0 = g_ref;
    g_f6_s0.wt_len = 2;
    g_f6_s0.wt_wave[1] = 0xF6;
    g_f6_s0.wt_note[1] = 0x08;
    let p_f6_s0 = compute_sustained_decay_extrapolation_penalty(&ref_steady, &g_f6_s0);
    assert!(p_f6_s0 > 0.40, "WT 0xF6:08 S=0 override must be penalized, got {p_f6_s0}");

    // 4. Header S=0 restored by WT 0xF6:F8 => zero penalty.
    let mut g_f6_s15 = g_s0_d14;
    g_f6_s15.wt_len = 2;
    g_f6_s15.wt_wave[1] = 0xF6;
    g_f6_s15.wt_note[1] = 0xF8;
    let p_f6_s15 = compute_sustained_decay_extrapolation_penalty(&ref_steady, &g_f6_s15);
    assert_eq!(p_f6_s15, 0.0, "WT 0xF6:F8 restore must have zero penalty, got {p_f6_s15}");

    // 5. Short note (0.25s) => zero penalty even with S=0 D=14.
    let mut ref_short = ref_steady.clone();
    ref_short.gate_frames = (0.25 * crate::sid_model::PAL_FPS).round() as usize;
    assert_eq!(compute_sustained_decay_extrapolation_penalty(&ref_short, &g_s0_d14), 0.0);

    // 6. Naturally decaying piano/pluck reference => zero penalty even with S=0 D=14.
    let mut ref_decay = ref_steady.clone();
    ref_decay.sust_early_rms = 0.70;
    ref_decay.sust_late_rms = 0.12;
    assert_eq!(compute_sustained_decay_extrapolation_penalty(&ref_decay, &g_s0_d14), 0.0);

    // 7. Live CPU/GPU parity check on RTX 4090.
    let Some(eng) = require_cuda_engine_or_skip("test_sustained_decay_extrapolation_and_gpu_parity") else {
        return;
    };
    let ref_h = eng.upload_ref_features(std::slice::from_ref(&ref_steady)).expect("upload ref failed");
    let genomes = [g_ref, g_s0_d14, g_f6_s0];
    let mut jobs = Vec::with_capacity(genomes.len());
    let mut max_nf = 0usize;
    let mut cpu_losses = Vec::with_capacity(genomes.len());
    for g in &genomes {
        let (wc, epc, rpc) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            g, pitch, gate_sec, 1.0, 1, None, true, true, Some(gate_sec + 0.30), None,
        );
        let fc = compute_audio_features_with_peak(&wc, sr, pitch, Some(gate_sec), epc, Some(rpc), 0);
        cpu_losses.push(compute_patch_loss(std::slice::from_ref(&ref_steady), &[fc], g, &[1.0], 0.0));
        let vf = renderer.build_voice_frames(g, pitch, gate_sec, 1.0, 1, true, Some(gate_sec + 0.30), 0.0);
        max_nf = max_nf.max(vf.n_frames);
        let nf = vf.n_frames;
        jobs.push(GpuNoteJob {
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
        });
    }
    let gpu_losses = eng
        .render_fused_losses_batch(
            &jobs,
            &[pitch; 3],
            &[Some(gate_sec); 3],
            &MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &genomes,
                sample_dyns: &[1.0],
                patch_flags: None,
                loss_cfg: LossEvalConfig {
                    brightness: 0.0,
                    multispeed: 1,
                    include_fine_am: false,
                    fast_f1_loss: false,
                },
            },
            FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: true,
                n_frames: max_nf,
                samples_per_frame: spf,
                n_out_samples: max_nf * spf,
                peak_norm: true,
            },
        )
        .expect("GPU loss eval failed");
    for (i, label) in ["S15", "S0_D14", "F6_S0"].iter().enumerate() {
        let diff = (gpu_losses[i] - cpu_losses[i]).abs();
        eprintln!("extrap parity [{label}]: cpu={:.6} gpu={:.6} diff={diff:.2e}", cpu_losses[i], gpu_losses[i]);
        assert!(diff < 1e-3, "CPU/GPU mismatch [{label}]: cpu={} gpu={} diff={diff}", cpu_losses[i], gpu_losses[i]);
    }
}

#[test]
fn test_cuda_types_roundtrips_clamping_and_tables() {
    use crate::loss::{compute_audio_features, AudioFeatures};
    use crate::resid_fp::chip_tables;

    // 1. GpuAudioFeatures roundtrip + clamping on oversized vectors & negative fields
    let wav: Vec<f32> = (0..4800)
        .map(|i| 0.4 * (std::f32::consts::TAU * 440.0 * (i as f32) / 48_000.0).sin())
        .collect();
    let af = compute_audio_features(&wav, 48_000, 69, Some(0.08), 1.0);
    let mut gpu_af = GpuAudioFeatures::from_audio_features(&af);
    let rt = gpu_af.to_audio_features();
    assert_eq!(rt.n_frames, af.n_frames);
    assert_eq!(rt.gate_frames, af.gate_frames);
    assert!((rt.raw_rms - af.raw_rms).abs() < 1e-6);
    assert_eq!(rt.att_harm, af.att_harm);
    assert_eq!(rt.sust_fine_spec, af.sust_fine_spec);

    // Truncation / negative clamp checks
    gpu_af.n_frames = (RESID_FEAT_MAX_FRAMES as i32) + 500;
    gpu_af.gate_frames = -10;
    gpu_af.rise_frame = -5;
    gpu_af.early_decay_len = 99;
    let clamped = gpu_af.to_audio_features();
    assert_eq!(clamped.n_frames, RESID_FEAT_MAX_FRAMES);
    assert_eq!(clamped.gate_frames, 0);
    assert_eq!(clamped.rise_frame, 0);
    assert_eq!(clamped.early_decay_len, 15);

    // NaN preservation/finite handling in from_audio_features -> to_audio_features
    let mut af_huge = AudioFeatures {
        rms: vec![0.25; RESID_FEAT_MAX_FRAMES + 32],
        n_frames: RESID_FEAT_MAX_FRAMES + 32,
        gate_frames: 12,
        raw_rms: f32::NAN,
        ..af
    };
    let gpu_huge = GpuAudioFeatures::from_audio_features(&af_huge);
    assert_eq!(gpu_huge.n_frames, RESID_FEAT_MAX_FRAMES as i32);
    assert!(gpu_huge.to_audio_features().raw_rms.is_nan());
    af_huge.rms.clear();

    // 2. DrumRefFeaturesGpu::from_drum_features (None vs Some far_tail_curve)
    let mut daf = crate::drums::compute_drum_audio_features(&wav, 48_000);
    daf.far_tail_curve = None;
    let d_gpu_none = DrumRefFeaturesGpu::from_drum_features(&daf, 48_000, 12_000);
    assert_eq!(d_gpu_none.has_far_tail, 0);
    assert_eq!(d_gpu_none.far_tail_curve, [0.0; 6]);
    assert_eq!(d_gpu_none.sr, 48_000);
    assert_eq!(d_gpu_none.n_samples, 12_000);

    daf.far_tail_curve = Some([0.1, 0.2, 0.3, 0.4, 0.5, 0.6]);
    let d_gpu_some = DrumRefFeaturesGpu::from_drum_features(&daf, 48_000, 48_000);
    assert_eq!(d_gpu_some.has_far_tail, 1);
    assert_eq!(d_gpu_some.far_tail_curve, [0.1, 0.2, 0.3, 0.4, 0.5, 0.6]);

    // 3. ChipTablesGpu::from_chip_tables (8580 + 6581)
    for &is_6581 in &[false, true] {
        let src = chip_tables(is_6581);
        let dst = ChipTablesGpu::from_chip_tables(src);
        assert_eq!(dst.is_6581, if is_6581 { 1 } else { 0 });
        assert_eq!(dst.dac, src.dac);
        assert_eq!(dst.env_dac, src.env_dac);
        assert_eq!(dst.voice_dc, src.voice_dc);
        assert_eq!(&dst.wftable[0..4096], &src.wftable[0]);
        assert_eq!(&dst.wftable[10 * 4096..11 * 4096], &src.wftable[10]);
    }
}

#[test]
fn test_cuda_microbatch_config_and_batch_feature_apis() {
    use crate::loss::{compute_audio_features_with_peak, RESID_PATCH_FLAG_PITCH_STATIC};

    // Config helpers return sane bounded defaults
    assert!(gpu_batch_wait_ms() >= 1);
    assert!(gpu_target_batch() >= 1);
    assert!(cuda_microbatch_min_jobs() >= 1);

    let Some(eng) = require_cuda_engine_or_skip("test_cuda_microbatch_config_and_batch_feature_apis") else {
        return;
    };

    // RefFeaturesHandle::as_features
    let sr = 48_000_u32;
    let renderer = FastGt2SidRenderer::new(sr, true, 1);
    let gate_sec = 0.20;
    let (g, job, nf) = build_simple_genome_and_job(SimpleJobSpec {
        wave: 0x41,
        firstwave: 0xFF,
        ad: 0x08,
        sr_adsr: 0xF0,
        pw: 0x0600,
        midi_pitch: 60,
        gate_sec,
        ring_mod_ratio: 1.498,
        filter: None,
        is_6581: false,
        trim_test_f0: false,
    });
    let (cpu_wav, cpu_ep, cpu_pk) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
        &g, 60, gate_sec, 1.0, 1, None, false, true, None, None,
    );
    let cpu_feat_static = compute_audio_features_with_peak(
        &cpu_wav,
        sr,
        60,
        Some(gate_sec),
        cpu_ep,
        Some(cpu_pk),
        RESID_PATCH_FLAG_PITCH_STATIC,
    );
    let ref_h = eng.upload_ref_features(std::slice::from_ref(&cpu_feat_static)).expect("upload_ref_features");
    assert_eq!(ref_h.len(), 1);
    assert!(!ref_h.is_empty());
    assert_eq!(ref_h.as_features().len(), 1);

    let cfg = FusedBatchConfig {
        sample_rate: sr,
        is_6581: false,
        aa_decimation: true,
        n_frames: nf,
        samples_per_frame: renderer.samples_per_frame,
        n_out_samples: nf * renderer.samples_per_frame,
        peak_norm: true,
    };

    // 1. render_fused_features_batch with patch_flags = PITCH_STATIC
    let gpu_feats = eng
        .render_fused_features_batch(
            std::slice::from_ref(&job),
            &[60],
            &[Some(gate_sec)],
            Some(&[RESID_PATCH_FLAG_PITCH_STATIC]),
            cfg,
        )
        .expect("render_fused_features_batch");
    assert_eq!(gpu_feats.len(), 1);
    assert_eq!(gpu_feats[0].sust_vib_cents, 0.0);
    assert!((gpu_feats[0].raw_rms - cpu_feat_static.raw_rms).abs() < 1e-3);

    // 2. submit_fused_features_microbatch & submit_fused_waveforms_microbatch
    assert!(eng
        .submit_fused_features_microbatch(vec![job.clone()], vec![], vec![Some(gate_sec)], None, cfg)
        .is_err());
    let mb_feats = eng
        .submit_fused_features_microbatch(
            vec![job.clone()],
            vec![60],
            vec![Some(gate_sec)],
            Some(vec![RESID_PATCH_FLAG_PITCH_STATIC]),
            cfg,
        )
        .expect("submit_fused_features_microbatch");
    assert_eq!(mb_feats.len(), 1);
    assert!((mb_feats[0].raw_rms - gpu_feats[0].raw_rms).abs() < 1e-6);

    let (mb_wavs, mb_eps, _mb_pks) = eng
        .submit_fused_waveforms_microbatch(vec![job.clone()], cfg)
        .expect("submit_fused_waveforms_microbatch");
    assert_eq!(mb_wavs.len(), 1);
    assert!(max_abs_diff(&mb_wavs[0], &cpu_wav) < 2e-5);
    assert!((mb_eps[0] - cpu_ep).abs() < 1e-4);

    // 3. apply_multi_dry_filter_grid_features_batch
    let (dry_w, dry_ep) = renderer.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(60, gate_sec, 1.0, 1), None, false, true);
    let filt = FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x60,
        filt_res: 0x04,
        filt_voice_mask: 0x01,
        ..Default::default()
    };
    let (fc, fr, fm, _) = build_static_filter_frames(Some(&filt), false, nf, 60);
    let md_feats = eng
        .apply_multi_dry_filter_grid_features_batch(
            &MultiDryFilterInputs {
                dry_wavs: &[&dry_w],
                dry_indices: &[0],
                env_peaks: &[dry_ep],
                trim_f0_per_job: &[false],
                filter_frames: &[(fc, fr, fm, true)],
                midi_pitches: &[60],
                gate_secs: &[Some(gate_sec)],
            },
            Some(&[RESID_PATCH_FLAG_PITCH_STATIC]),
            cfg,
        )
        .expect("apply_multi_dry_filter_grid_features_batch");
    assert_eq!(md_feats.len(), 1);
    assert!(md_feats[0].raw_rms > 0.0);

    // 4. render_cross_sid_layer_mix_features
    let fixed_wav = vec![0.2_f32; cfg.n_out_samples];
    let cs_feats = eng
        .render_cross_sid_layer_mix_features(
            &CrossSidMixInputs {
                layer_jobs: &[job],
                fixed_wavs: &[&fixed_wav],
                fixed_peaks: &[0.2],
                fixed_raw_peaks: &[0.2],
                mixes: &[CrossSidMixSpec {
                    layer_job_idx: 0,
                    fixed_idx: 0,
                    fixed_gain_sum: 1.0,
                    layer_vol: 10,
                    midi_pitch: 60,
                    gate_sec: Some(gate_sec),
                }],
            },
            Some(&[RESID_PATCH_FLAG_PITCH_STATIC]),
            cfg,
        )
        .expect("render_cross_sid_layer_mix_features");
    assert_eq!(cs_feats.len(), 1);
    assert!(cs_feats[0].raw_rms > 0.0);
}
}
