use chipforge_dsp::autotune::{
    eval_single_genome_ex, render_cross_sid_mix, trim_preroll_silence, NoteSample,
};
use chipforge_dsp::cuda_backend::{global_cuda_engine, GpuNoteJob};
use chipforge_dsp::loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use chipforge_dsp::sf2_synth::{render_sf2_probe, ProbeRenderRequest};
use chipforge_dsp::shared_opt::hz_to_gt2_cutoff_byte;
use chipforge_dsp::sid_model::{sanitize_pulsetable, FastGt2SidRenderer, FilterSpec, SidGenome};
use rand::{rngs::SmallRng, RngExt, SeedableRng};
use rayon::prelude::*;
use std::env;
use std::time::Instant;

const GM_PROGS: [i32; 16] = [0, 4, 6, 11, 16, 19, 24, 33, 40, 48, 56, 65, 73, 80, 81, 88];

const MUSICAL_RATIOS: [f32; 12] = [
    0.5, std::f32::consts::FRAC_1_SQRT_2, 1.0, std::f32::consts::SQRT_2, 1.5, 2.0, 2.5, 2.8284, 3.0, std::f32::consts::PI, 3.5, 4.0,
];

fn gm_name(prog: i32) -> &'static str {
    match prog {
        0 => "Piano",
        4 => "E-Piano",
        6 => "Harpsichord",
        11 => "Vibraphone",
        16 => "DrawbarOrg",
        19 => "ChurchOrg",
        24 => "NylonGtr",
        33 => "FingerBass",
        40 => "Violin",
        48 => "Strings",
        56 => "Trumpet",
        65 => "AltoSax",
        73 => "Flute",
        80 => "SquareLead",
        81 => "SawLead",
        88 => "NewAgePad",
        _ => "Unknown",
    }
}

fn build_gpu_job(
    renderer: &FastGt2SidRenderer,
    g: &SidGenome,
    f: &FilterSpec,
    pitch: i32,
    gate_sec: f64,
    total_sec: f64,
) -> GpuNoteJob {
    let mut gg = *g;
    sanitize_pulsetable(&mut gg);
    let vf = renderer.build_voice_frames_ex(
        &gg,
        pitch,
        gate_sec,
        1.0,
        1,
        true,
        None,
        Some(total_sec),
        0.0,
    );
    let n_frames = vf.n_frames;
    let voice_is_filtered = f.filt_enabled != 0 && (f.filt_voice_mask & 0x01) != 0;

    let mut frame_cut = vec![f.filt_cutoff; n_frames];
    if voice_is_filtered && f.filt_env_ticks > 0 && f.filt_env_step != 0 {
        let env_start = f.filt_env_start as i32;
        let env_step = f.filt_env_step as i32;
        let sweep_n = (f.filt_env_ticks as usize).clamp(1, 127).min(n_frames);
        for (i, slot) in frame_cut.iter_mut().take(sweep_n).enumerate() {
            *slot = (env_start + (i as i32) * env_step).clamp(0, 255) as u8;
        }
    }

    GpuNoteJob {
        frame_ctrl: vf.frame_ctrl,
        frame_freq: vf.frame_freq,
        frame_pw: vf.frame_pw,
        frame_ad: vf.frame_ad,
        frame_sr: vf.frame_sr,
        frame_cut,
        frame_res: vec![f.filt_res & 0x0F; n_frames],
        frame_fmode: vec![
            if voice_is_filtered {
                (f.filt_mode & 0xF0) | (f.filt_voice_mask & 0x0F)
            } else {
                0
            };
            n_frames
        ],
        voice_is_filtered,
        trim_test_f0: vf.has_test_f0,
        ring_mod_ratio: gg.ring_mod_ratio,
        mod_ratio_end: gg.mod_ratio_end,
        mod_sweep_ticks: gg.mod_sweep_ticks,
    }
}

fn sample_ringmod_or_sync(rng: &mut SmallRng, f_anchor_hz: f32) -> (SidGenome, FilterSpec) {
    let mut g = SidGenome::default();
    let is_ring = rng.random_bool(0.65);
    let ring_waves = [0x15u8, 0x35, 0x55, 0x75];
    let sync_waves = [0x13u8, 0x23, 0x43, 0x63];
    let sust_wave = if is_ring {
        ring_waves[rng.random_range(0..ring_waves.len())]
    } else {
        sync_waves[rng.random_range(0..sync_waves.len())]
    };

    let mut att_wave = sust_wave;
    let mut att_ticks = 0u8;
    if rng.random_bool(0.30) {
        att_wave = if rng.random_bool(0.5) { 0x81 } else { sust_wave };
        att_ticks = rng.random_range(1..=3);
    }

    if att_ticks > 0 {
        g.wt_wave[0] = att_wave;
        g.wt_note[0] = if att_wave == 0x81 {
            rng.random_range(0x90..=0xC0)
        } else {
            0x80
        };
        if att_ticks > 1 {
            g.wt_len = 3;
            g.wt_wave[1] = att_ticks - 1;
            g.wt_note[1] = 0x80;
            g.wt_wave[2] = sust_wave;
            g.wt_note[2] = 0x00;
        } else {
            g.wt_len = 2;
            g.wt_wave[1] = sust_wave;
            g.wt_note[1] = 0x00;
        }
    } else {
        g.wt_len = 1;
        g.wt_wave[0] = sust_wave;
        g.wt_note[0] = 0x00;
    }
    g.wt_loop = -1;

    let max_ratio = (3848.0 / f_anchor_hz).min(12.0);
    let ratio = if rng.random_bool(0.5) {
        let base = MUSICAL_RATIOS[rng.random_range(0..MUSICAL_RATIOS.len())];
        (base * rng.random_range(0.96f32..1.04f32)).clamp(0.35, max_ratio)
    } else {
        let lo = 0.35f32.ln();
        let hi = max_ratio.ln();
        rng.random_range(lo..hi).exp()
    };
    g.ring_mod_ratio = ratio;

    let att = rng.random_range(0u8..=5);
    let dec = rng.random_range(3u8..=10);
    let sus = rng.random_range(4u8..=15);
    let rel = rng.random_range(3u8..=10);
    g.ad = (att << 4) | dec;
    g.sr = (sus << 4) | rel;
    g.pt_init = rng.random_range(0x0180u16..=0x0E00u16);
    g.pt_att_ticks = rng.random_range(0..=4);
    g.pt_att_delta = rng.random_range(-16..=16);

    let mut f = FilterSpec::default();
    if rng.random_bool(0.75) {
        f.filt_enabled = 1;
        let modes = [0x90u8, 0xA0, 0xC0, 0xB0, 0xD0];
        f.filt_mode = modes[rng.random_range(0..modes.len())];
        let lo_hz = (0.4 * f_anchor_hz).max(40.0);
        let hi_hz = (16.0 * f_anchor_hz).min(12000.0);
        let cut_hz = rng.random_range(lo_hz.ln()..hi_hz.ln()).exp();
        f.filt_cutoff = hz_to_gt2_cutoff_byte(cut_hz, false);
        f.filt_res = rng.random_range(0..=14);
        f.filt_voice_mask = 0x01;
        if rng.random_bool(0.4) {
            f.filt_env_start = rng.random_range(80..=230);
            f.filt_env_ticks = rng.random_range(4..=16);
            f.filt_env_step = rng.random_range(-12..=8);
        }
    }
    (g, f)
}

fn sample_diverse_1v(rng: &mut SmallRng, role: usize, f_anchor_hz: f32) -> (SidGenome, FilterSpec) {
    let mut g = SidGenome::default();
    let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
    let sust_wave = match role {
        0 => [0x11u8, 0x31, 0x41, 0x51][rng.random_range(0..4)], // Low-Body
        1 => [0x21u8, 0x41, 0x61, 0x71][rng.random_range(0..4)], // High-Formant
        _ => waves[rng.random_range(0..waves.len())],
    };

    if role == 2 || rng.random_bool(0.35) {
        // Attack transient role
        g.wt_len = 2;
        g.wt_wave[0] = if rng.random_bool(0.55) { 0x81 } else { 0x41 };
        g.wt_note[0] = if g.wt_wave[0] == 0x81 {
            rng.random_range(0x88..=0xC8)
        } else {
            0x80
        };
        g.wt_wave[1] = sust_wave;
        g.wt_note[1] = 0x00;
    } else {
        g.wt_len = 1;
        g.wt_wave[0] = sust_wave;
        g.wt_note[0] = 0x00;
    }
    g.wt_loop = -1;

    let att = if role == 2 {
        0
    } else {
        rng.random_range(0u8..=6)
    };
    let dec = if role == 2 {
        rng.random_range(2u8..=7)
    } else {
        rng.random_range(4u8..=11)
    };
    let sus = if role == 2 {
        rng.random_range(0u8..=6)
    } else {
        rng.random_range(5u8..=15)
    };
    let rel = rng.random_range(3u8..=10);
    g.ad = (att << 4) | dec;
    g.sr = (sus << 4) | rel;
    g.pt_init = rng.random_range(0x0100u16..=0x0E80u16);
    g.pt_att_ticks = rng.random_range(0..=6);
    g.pt_att_delta = rng.random_range(-20..=20);

    let mut f = FilterSpec::default();
    let use_filter = match role {
        0 => rng.random_bool(0.85), // Low-Body -> mostly LP
        1 => rng.random_bool(0.90), // High-Formant -> BP/HP/Notch
        _ => rng.random_bool(0.70),
    };
    if use_filter {
        f.filt_enabled = 1;
        f.filt_mode = match role {
            0 => 0x90, // LP
            1 => [0xA0u8, 0xC0, 0xB0, 0xD0][rng.random_range(0..4)],
            _ => [0x90u8, 0xA0, 0xC0, 0xB0, 0xD0][rng.random_range(0..5)],
        };
        let (lo_hz, hi_hz) = match role {
            0 => (80.0f32, (4.0 * f_anchor_hz).min(2000.0)),
            1 => ((2.0 * f_anchor_hz).max(400.0), 10000.0f32),
            _ => (60.0f32, 10000.0f32),
        };
        let cut_hz = rng.random_range(lo_hz.ln()..hi_hz.ln()).exp();
        f.filt_cutoff = hz_to_gt2_cutoff_byte(cut_hz, false);
        f.filt_res = rng.random_range(0..=14);
        f.filt_voice_mask = 0x01;
        if rng.random_bool(0.45) {
            f.filt_env_start = rng.random_range(60..=240);
            f.filt_env_ticks = rng.random_range(3..=18);
            f.filt_env_step = rng.random_range(-14..=10);
        }
    }
    (g, f)
}

#[inline]
fn erb_norm_to_power(v: f32) -> f32 {
    // norm_erb_mat[f][b] = clamp(10 * log10(ratio), -60, 0) / 60 + 1
    10.0f32.powf((v.clamp(0.0, 1.0) - 1.0) * 6.0)
}

#[inline]
fn power_ratio_to_erb_norm(r: f32) -> f32 {
    let db = (10.0f32 * r.max(1e-6).log10()).clamp(-60.0, 0.0);
    db / 60.0 + 1.0
}

fn feature_power_384(f: &AudioFeatures) -> [f32; 384] {
    let mut out = [0.0f32; 384];
    for t in 0..16 {
        let env = if t < 2 {
            f.rms.first().copied().unwrap_or(f.sust_early_rms).max(0.02)
        } else if t < 7 {
            f.sust_early_rms.max(0.02)
        } else if t < 12 {
            f.sust_late_rms.max(0.02)
        } else {
            f.rel_rms.max(0.01)
        };
        let p_scale = env * env;
        let row = t * 24;
        for b in 0..24 {
            out[row + b] = erb_norm_to_power(f.erb_grid_16x24[row + b]) * p_scale;
        }
    }
    out
}

fn asym_erb_score(cand: &AudioFeatures, target: &AudioFeatures) -> f32 {
    // Lower is better: penalize invented energy 3x harder than missing energy
    let mut err = 0.0f32;
    for i in 0..384 {
        let d = cand.erb_grid_16x24[i] - target.erb_grid_16x24[i];
        if d > 0.0 {
            err += 3.0 * d * d;
        } else {
            err += d * d;
        }
    }
    for i in 0..48 {
        let d = cand.sust_fine_spec[i] - target.sust_fine_spec[i];
        if d > 0.0 {
            err += 4.0 * d * d;
        } else {
            err += d * d;
        }
    }
    err
}

struct Cross2vLayer<'a> {
    genome: &'a SidGenome,
    filter: &'a FilterSpec,
    vol: u8,
}

fn eval_exact_cross2v(
    l1: Cross2vLayer<'_>,
    l2: Cross2vLayer<'_>,
    ref_feat: &AudioFeatures,
    sample: &NoteSample,
    sr: u32,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    let mut gg1 = *l1.genome;
    let mut gg2 = *l2.genome;
    sanitize_pulsetable(&mut gg1);
    sanitize_pulsetable(&mut gg2);
    let f1_opt = if l1.filter.filt_enabled != 0 { Some(l1.filter) } else { None };
    let f2_opt = if l2.filter.filt_enabled != 0 { Some(l2.filter) } else { None };
    let (mix, _) = render_cross_sid_mix(
        &[(&gg1, f1_opt, 0.0, l1.vol), (&gg2, f2_opt, 0.0, l2.vol)],
        sample,
        renderer,
        false,
    );
    let trimmed = trim_preroll_silence(&mix, sr);
    let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    let cf = compute_audio_features(trimmed, sr, sample.midi_pitch, Some(sample.gate_sec as f64), peak);
    compute_patch_loss(std::slice::from_ref(ref_feat), &[cf], &gg1, &[1.0f32], 1.0)
}

fn main() -> Result<(), String> {
    let sf2_path = env::args()
        .nth(1)
        .or_else(|| env::var("CHIPFORGE_SF2").ok())
        .unwrap_or_else(|| "MuseScore_General.sf2".to_string());

    let sr: u32 = 24_000;
    let pitch: i32 = 60; // C4
    let f_anchor_hz: f32 = 261.6256;
    let gate_sec: f64 = 0.80;
    let total_sec: f64 = 1.24;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let n_frames = ((total_sec * renderer.eff_fps).round() as usize).max(4);
    let spf = ((sr as f64 / renderer.eff_fps).round() as usize).max(16);
    let n_out = n_frames * spf;

    let cuda = global_cuda_engine().ok_or("CUDA engine required")?;

    let mut targets_sample: Vec<NoteSample> = Vec::with_capacity(GM_PROGS.len());
    let mut targets_feat: Vec<AudioFeatures> = Vec::with_capacity(GM_PROGS.len());
    let mut targets_pow: Vec<[f32; 384]> = Vec::with_capacity(GM_PROGS.len());

    for &prog in &GM_PROGS {
        let progs = [prog];
        let mut req = ProbeRenderRequest::normalized(
            &sf2_path,
            &progs,
            pitch,
            gate_sec as f32,
            total_sec as f32,
            sr,
            false,
        );
        req.velocity = 100;
        let wav = render_sf2_probe(&req)?;
        let trimmed = trim_preroll_silence(&wav, sr);
        let trim_sec = wav.len().saturating_sub(trimmed.len()) as f64 / (sr as f64);
        let eff_gate = (gate_sec - trim_sec).max(0.05);
        let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
        let feat = compute_audio_features(trimmed, sr, pitch, Some(eff_gate), peak);
        targets_pow.push(feature_power_384(&feat));
        targets_sample.push(NoteSample {
            midi_pitch: pitch,
            gate_sec: eff_gate as f32,
            velocity_dyn: 1.0,
        });
        targets_feat.push(feat);
    }

    // =========================================================================
    // PART A: RingMod / Hard-Sync Reverse Bucket Discovery
    // =========================================================================
    let n_ring = 8192usize;
    let t_ring = Instant::now();
    let mut rng = SmallRng::seed_from_u64(0xCAFE_8580_u64);
    let mut ring_patches: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(n_ring);
    let mut ring_feats: Vec<AudioFeatures> = Vec::with_capacity(n_ring);

    let chunk = 1024usize;
    for c_start in (0..n_ring).step_by(chunk) {
        let cur = (n_ring - c_start).min(chunk);
        let mut jobs = Vec::with_capacity(cur);
        let pitches = vec![pitch; cur];
        let gates = vec![Some(gate_sec); cur];
        for _ in 0..cur {
            let (g, f) = sample_ringmod_or_sync(&mut rng, f_anchor_hz);
            jobs.push(build_gpu_job(&renderer, &g, &f, pitch, gate_sec, total_sec));
            ring_patches.push((g, f));
        }
        let feats = cuda.render_fused_features_batch(
            &jobs,
            &pitches,
            &gates,
            None,
            chipforge_dsp::cuda_backend::FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: false,
                n_frames,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )?;
        ring_feats.extend(feats);
    }
    let dt_ring_gpu = t_ring.elapsed().as_secs_f64();

    // Score all 8192 RingMod/Sync patches against all 16 SF2 buckets simultaneously
    let ring_best_losses: Vec<f32> = (0..GM_PROGS.len())
        .into_par_iter()
        .map(|ti| {
            let mut scored: Vec<(f32, usize)> = (0..n_ring)
                .map(|ci| (asym_erb_score(&ring_feats[ci], &targets_feat[ti]), ci))
                .collect();
            scored.sort_by(|a, b| a.0.total_cmp(&b.0));

            // Keep Top-8 ratio-diversified candidates & evaluate exact loss
            let mut chosen: Vec<usize> = Vec::with_capacity(8);
            for &(_, idx) in &scored {
                let r = ring_patches[idx].0.ring_mod_ratio;
                if chosen.iter().all(|&c| (ring_patches[c].0.ring_mod_ratio - r).abs() > 0.12) {
                    chosen.push(idx);
                    if chosen.len() == 8 {
                        break;
                    }
                }
            }
            if chosen.len() < 8 {
                for &(_, idx) in &scored {
                    if !chosen.contains(&idx) {
                        chosen.push(idx);
                        if chosen.len() == 8 {
                            break;
                        }
                    }
                }
            }

            let mut best = f32::INFINITY;
            let samples = [targets_sample[ti]];
            let ref_feats = [targets_feat[ti].clone()];
            for &ci in &chosen {
                let (mut g, ref f) = ring_patches[ci];
                sanitize_pulsetable(&mut g);
                let f_opt = if f.filt_enabled != 0 { Some(f) } else { None };
                let l = eval_single_genome_ex(&g, &samples, &ref_feats, f_opt, 1, 0.0, &renderer, false);
                if l < best {
                    best = l;
                }
            }
            best
        })
        .collect();

    // =========================================================================
    // PART B: Green-Field CrossSid2v Power-ERB All-Pairs (K=256 -> 32,640 pairs)
    // =========================================================================
    let m_1v = 4096usize;
    let t_2v = Instant::now();
    let mut pool_patches: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(m_1v);
    let mut pool_feats: Vec<AudioFeatures> = Vec::with_capacity(m_1v);
    let mut pool_pow: Vec<[f32; 384]> = Vec::with_capacity(m_1v);

    for c_start in (0..m_1v).step_by(chunk) {
        let cur = (m_1v - c_start).min(chunk);
        let mut jobs = Vec::with_capacity(cur);
        let pitches = vec![pitch; cur];
        let gates = vec![Some(gate_sec); cur];
        for k in 0..cur {
            let role = (c_start + k) % 4; // 0:LowBody, 1:HighFormant, 2:Attack, 3:General
            let (g, f) = sample_diverse_1v(&mut rng, role, f_anchor_hz);
            jobs.push(build_gpu_job(&renderer, &g, &f, pitch, gate_sec, total_sec));
            pool_patches.push((g, f));
        }
        let feats = cuda.render_fused_features_batch(
            &jobs,
            &pitches,
            &gates,
            None,
            chipforge_dsp::cuda_backend::FusedBatchConfig {
                sample_rate: sr,
                is_6581: false,
                aa_decimation: false,
                n_frames,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )?;
        for f in &feats {
            pool_pow.push(feature_power_384(f));
        }
        pool_feats.extend(feats);
    }
    let dt_2v_gpu = t_2v.elapsed().as_secs_f64();

    let t_pairs = Instant::now();
    let cross2v_best_losses: Vec<(f32, f32, u8, u8)> = (0..GM_PROGS.len())
        .into_par_iter()
        .map(|ti| {
            let t_pow = &targets_pow[ti];
            let t_feat = &targets_feat[ti];
            let max_t = t_pow.iter().copied().fold(1e-6f32, f32::max);
            let eps = 0.03 * max_t;
            let mut gamma = [0.0f32; 384];
            for b in 0..384 {
                gamma[b] = (t_pow[b] + eps).powf(-0.85);
            }

            // Select K = 256 diverse candidates (64 per mask)
            let mut s_low: Vec<(f32, usize)> = Vec::with_capacity(m_1v);
            let mut s_high: Vec<(f32, usize)> = Vec::with_capacity(m_1v);
            let mut s_att: Vec<(f32, usize)> = Vec::with_capacity(m_1v);
            let mut s_under: Vec<(f32, usize)> = Vec::with_capacity(m_1v);

            for i in 0..m_1v {
                let p = &pool_pow[i];
                let pf = &pool_feats[i];
                let mut e_low = 0.0f32;
                let mut e_high = 0.0f32;
                let mut e_att = 0.0f32;
                let mut e_under = 0.0f32;
                for t in 0..16 {
                    let row = t * 24;
                    for b in 0..24 {
                        let d = pf.erb_grid_16x24[row + b] - t_feat.erb_grid_16x24[row + b];
                        let w_sq = if d > 0.0 { 4.0 * d * d } else { d * d };
                        if b < 10 {
                            e_low += w_sq;
                        } else {
                            e_high += w_sq;
                        }
                        if t < 3 {
                            e_att += w_sq;
                        }
                        let du = p[row + b] - t_pow[row + b];
                        let wu = if du > 0.0 { 15.0 * du } else { -du };
                        e_under += wu * gamma[row + b];
                    }
                }
                s_low.push((e_low, i));
                s_high.push((e_high, i));
                s_att.push((e_att, i));
                s_under.push((e_under, i));
            }
            s_low.sort_by(|a, b| a.0.total_cmp(&b.0));
            s_high.sort_by(|a, b| a.0.total_cmp(&b.0));
            s_att.sort_by(|a, b| a.0.total_cmp(&b.0));
            s_under.sort_by(|a, b| a.0.total_cmp(&b.0));

            let mut k_idx: Vec<usize> = Vec::with_capacity(256);
            let mut used = vec![false; m_1v];
            for list in [&s_low, &s_high, &s_att, &s_under] {
                let mut added = 0;
                for &(_, idx) in list {
                    if !used[idx] {
                        used[idx] = true;
                        k_idx.push(idx);
                        added += 1;
                        if added == 64 {
                            break;
                        }
                    }
                }
            }

            // Pre-scale K candidates by gamma (O(K))
            let k_len = k_idx.len();
            let mut p_tilde: Vec<[f32; 384]> = Vec::with_capacity(k_len);
            let mut g_diag: Vec<f32> = Vec::with_capacity(k_len);
            let mut b_rhs: Vec<f32> = Vec::with_capacity(k_len);
            let mut t_tilde = [0.0f32; 384];
            for b in 0..384 {
                t_tilde[b] = gamma[b] * t_pow[b];
            }
            for &idx in &k_idx {
                let mut pt = [0.0f32; 384];
                let mut gd = 0.0f32;
                let mut br = 0.0f32;
                for b in 0..384 {
                    let v = gamma[b] * pool_pow[idx][b];
                    pt[b] = v;
                    gd += v * v;
                    br += v * t_tilde[b];
                }
                p_tilde.push(pt);
                g_diag.push(gd.max(1e-12));
                b_rhs.push(br);
            }

            // All-Pairs check: 32,640 pairs with closed-form 2x2 NNLS + 3-point dB stencil
            let mut top_pairs: Vec<(f32, usize, usize, u8, u8)> = Vec::with_capacity(4096);
            for i in 0..k_len {
                let g11 = g_diag[i];
                let b1 = b_rhs[i];
                let pt1 = &p_tilde[i];
                let p1 = &pool_pow[k_idx[i]];
                for j in (i + 1)..k_len {
                    let g22 = g_diag[j];
                    let b2 = b_rhs[j];
                    let pt2 = &p_tilde[j];
                    let p2 = &pool_pow[k_idx[j]];

                    let mut g12 = 0.0f32;
                    for b in 0..384 {
                        g12 += pt1[b] * pt2[b];
                    }
                    let det = g11 * g22 - g12 * g12;
                    let (mut w1, mut w2) = if det > 1e-12 {
                        ((g22 * b1 - g12 * b2) / det, (-g12 * b1 + g11 * b2) / det)
                    } else {
                        (b1 / g11, 0.0)
                    };
                    if w1 < 0.0 {
                        w1 = 0.0;
                        w2 = (b2 / g22).max(0.0);
                    } else if w2 < 0.0 {
                        w2 = 0.0;
                        w1 = (b1 / g11).max(0.0);
                    }
                    let w_max = w1.max(w2).max(1e-12);
                    let w_min = w1.min(w2);
                    let v_star = ((15.0 * (w_min / w_max).sqrt()).round() as i32).clamp(1, 15);
                    let first_is_max = w1 >= w2;

                    // 3-point discrete stencil in {v*-1, v*, v*+1}
                    let mut best_v_err = f32::INFINITY;
                    let mut best_v1 = 15u8;
                    let mut best_v2 = 15u8;
                    for dv in -1..=1 {
                        let v_m = (v_star + dv).clamp(1, 15) as u8;
                        let (v1, v2) = if first_is_max { (15u8, v_m) } else { (v_m, 15u8) };
                        let a1 = (v1 as f32 / 15.0).powi(2);
                        let a2 = (v2 as f32 / 15.0).powi(2);

                        let mut err = 0.0f32;
                        let mut env_err = 0.0f32;
                        for t in 0..16 {
                            let row = t * 24;
                            let mut row_max = 1e-9f32;
                            let mut t_row_max = 1e-9f32;
                            for b in 0..24 {
                                let pm = a1 * p1[row + b] + a2 * p2[row + b];
                                if pm > row_max {
                                    row_max = pm;
                                }
                                if t_pow[row + b] > t_row_max {
                                    t_row_max = t_pow[row + b];
                                }
                            }
                            let e_m = (row_max.sqrt()).max(1e-4);
                            let e_t = (t_row_max.sqrt()).max(1e-4);
                            let e_diff = (e_m / e_t).ln();
                            env_err += e_diff * e_diff;

                            for b in 0..24 {
                                let pm = a1 * p1[row + b] + a2 * p2[row + b];
                                let db_norm = power_ratio_to_erb_norm(pm / row_max);
                                let d = db_norm - t_feat.erb_grid_16x24[row + b];
                                err += if d > 0.0 { 3.0 * d * d } else { d * d };
                            }
                        }
                        err += 12.0 * env_err;
                        if err < best_v_err {
                            best_v_err = err;
                            best_v1 = v1;
                            best_v2 = v2;
                        }
                    }
                    top_pairs.push((best_v_err, k_idx[i], k_idx[j], best_v1, best_v2));
                }
            }
            top_pairs.sort_by(|a, b| a.0.total_cmp(&b.0));

            // Evaluate Top-8 diverse pairs with exact reSID-fp + compute_patch_loss
            let mut best_loss = f32::INFINITY;
            let mut best_idx1 = 0usize;
            let mut best_idx2 = 0usize;
            let mut best_v1 = 15u8;
            let mut best_v2 = 15u8;
            for &(_, idx1, idx2, v1, v2) in top_pairs.iter().take(8) {
                let l = eval_exact_cross2v(
                    Cross2vLayer {
                        genome: &pool_patches[idx1].0,
                        filter: &pool_patches[idx1].1,
                        vol: v1,
                    },
                    Cross2vLayer {
                        genome: &pool_patches[idx2].0,
                        filter: &pool_patches[idx2].1,
                        vol: v2,
                    },
                    t_feat,
                    &targets_sample[ti],
                    sr,
                    &renderer,
                );
                if l < best_loss {
                    best_loss = l;
                    best_idx1 = idx1;
                    best_idx2 = idx2;
                    best_v1 = v1;
                    best_v2 = v2;
                }
            }

            // 50-step joint mix polish (vol, detune, cutoff, pw, ad/sr)
            let mut cur_g1 = pool_patches[best_idx1].0;
            let mut cur_f1 = pool_patches[best_idx1].1;
            let mut cur_g2 = pool_patches[best_idx2].0;
            let mut cur_f2 = pool_patches[best_idx2].1;
            let mut cur_v1 = best_v1;
            let mut cur_v2 = best_v2;
            let mut cur_det2 = 0.0f32;
            let mut sa_best = best_loss;
            let mut cur_l = best_loss;
            let mut prng = SmallRng::seed_from_u64(0x5A50_0000 + ti as u64);

            for step in 0..50usize {
                let frac = 1.0 - (step as f32 / 50.0);
                let temp = (0.04 * frac * frac).max(0.001);
                let mut cg1 = cur_g1;
                let mut cf1 = cur_f1;
                let mut cg2 = cur_g2;
                let mut cf2 = cur_f2;
                let mut cv1 = cur_v1;
                let mut cv2 = cur_v2;
                let mut cdet2 = cur_det2;

                match prng.random_range(0..6usize) {
                    0 => {
                        if prng.random_bool(0.5) {
                            cv1 = (cv1 as i32 + prng.random_range(-3..=3)).clamp(1, 15) as u8;
                        } else {
                            cv2 = (cv2 as i32 + prng.random_range(-3..=3)).clamp(1, 15) as u8;
                        }
                    }
                    1 => {
                        cdet2 = (cdet2 + prng.random_range(-10.0f32..=10.0)).clamp(-30.0, 30.0);
                    }
                    2 => {
                        let f_mut = if prng.random_bool(0.5) { &mut cf1 } else { &mut cf2 };
                        if f_mut.filt_enabled != 0 {
                            f_mut.filt_cutoff = (f_mut.filt_cutoff as i32 + prng.random_range(-20..=20)).clamp(0, 255) as u8;
                            f_mut.filt_res = (f_mut.filt_res as i32 + prng.random_range(-3..=3)).clamp(0, 15) as u8;
                        }
                    }
                    3 => {
                        let g_mut = if prng.random_bool(0.5) { &mut cg1 } else { &mut cg2 };
                        g_mut.pt_init = (g_mut.pt_init as i32 + prng.random_range(-200..=200)).clamp(0x0080, 0x0F80) as u16;
                    }
                    4 => {
                        let g_mut = if prng.random_bool(0.5) { &mut cg1 } else { &mut cg2 };
                        let s = ((g_mut.sr >> 4) as i32 + prng.random_range(-3..=3)).clamp(0, 15) as u8;
                        let r = ((g_mut.sr & 0x0F) as i32 + prng.random_range(-2..=2)).clamp(0, 15) as u8;
                        g_mut.sr = (s << 4) | r;
                    }
                    _ => {
                        let g_mut = if prng.random_bool(0.5) { &mut cg1 } else { &mut cg2 };
                        let a = ((g_mut.ad >> 4) as i32 + prng.random_range(-2..=2)).clamp(0, 15) as u8;
                        let d = ((g_mut.ad & 0x0F) as i32 + prng.random_range(-2..=2)).clamp(0, 15) as u8;
                        g_mut.ad = (a << 4) | d;
                    }
                }

                sanitize_pulsetable(&mut cg1);
                sanitize_pulsetable(&mut cg2);
                let f1_opt = if cf1.filt_enabled != 0 { Some(&cf1) } else { None };
                let f2_opt = if cf2.filt_enabled != 0 { Some(&cf2) } else { None };
                let (mix, _) = render_cross_sid_mix(
                    &[(&cg1, f1_opt, 0.0, cv1), (&cg2, f2_opt, cdet2, cv2)],
                    &targets_sample[ti],
                    &renderer,
                    false,
                );
                let trimmed = trim_preroll_silence(&mix, sr);
                let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
                let cf = compute_audio_features(trimmed, sr, pitch, Some(targets_sample[ti].gate_sec as f64), peak);
                let nl = compute_patch_loss(std::slice::from_ref(t_feat), &[cf], &cg1, &[1.0f32], 1.0);
                if nl < cur_l || prng.random::<f32>() < ((cur_l - nl) / temp).exp() {
                    cur_g1 = cg1;
                    cur_f1 = cf1;
                    cur_g2 = cg2;
                    cur_f2 = cf2;
                    cur_v1 = cv1;
                    cur_v2 = cv2;
                    cur_det2 = cdet2;
                    cur_l = nl;
                    if nl < sa_best {
                        sa_best = nl;
                    }
                }
            }
            (best_loss, sa_best, best_v1, best_v2)
        })
        .collect();
    let dt_pairs = t_pairs.elapsed().as_secs_f64();

    println!(
        "\n=== Green-Field Discovery Benchmark (C4=60, sr=24kHz, 0 SA iterations) ==="
    );
    println!(
        "GPU render: RingMod {} patches in {:.2}s | 1V-Pool {} patches in {:.2}s | All-Pairs+ExactTop8 in {:.2}s\n",
        n_ring, dt_ring_gpu, m_1v, dt_2v_gpu, dt_pairs
    );
    println!(
        "{:>4} {:<12} | {:>10} | {:>10} | {:>10} {:>7}",
        "GM", "Instrument", "RingMod@0", "Cross2V@0", "Cross2V_50", "Vol1:2"
    );
    println!("{}", "-".repeat(65));

    let mut sum_ring = 0.0f32;
    let mut sum_2v = 0.0f32;
    let mut sum_2v_sa = 0.0f32;
    let mut v_ring = Vec::new();
    let mut v_2v = Vec::new();
    let mut v_2v_sa = Vec::new();
    for (i, &prog) in GM_PROGS.iter().enumerate() {
        let lr = ring_best_losses[i];
        let (l2, l2_sa, v1, v2) = cross2v_best_losses[i];
        sum_ring += lr;
        sum_2v += l2;
        sum_2v_sa += l2_sa;
        v_ring.push(lr);
        v_2v.push(l2);
        v_2v_sa.push(l2_sa);
        println!(
            "{:>4} {:<12} | {:>10.4} | {:>10.4} | {:>10.4} {:>3}:{:<3}",
            prog,
            gm_name(prog),
            lr,
            l2,
            l2_sa,
            v1,
            v2
        );
    }
    v_ring.sort_by(|a, b| a.total_cmp(b));
    v_2v.sort_by(|a, b| a.total_cmp(b));
    v_2v_sa.sort_by(|a, b| a.total_cmp(b));
    println!("{}", "-".repeat(65));
    println!(
        "Mean:            | {:>10.4} | {:>10.4} | {:>10.4}",
        sum_ring / 16.0,
        sum_2v / 16.0,
        sum_2v_sa / 16.0
    );
    println!(
        "Median:          | {:>10.4} | {:>10.4} | {:>10.4}",
        0.5 * (v_ring[7] + v_ring[8]),
        0.5 * (v_2v[7] + v_2v[8]),
        0.5 * (v_2v_sa[7] + v_2v_sa[8])
    );

    Ok(())
}
