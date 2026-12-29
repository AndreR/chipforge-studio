use chipforge_dsp::cuda_backend::{global_cuda_engine, GpuNoteJob};
use chipforge_dsp::resid_fp::EnvelopeGeneratorFp;
use rand::{rngs::SmallRng, RngExt, SeedableRng};
use std::env;
use std::fs::{self, File};
use std::io::{BufWriter, Write};
use std::path::Path;
use std::time::Instant;

const MAGIC: u32 = 0x4346_4653; // "CFFS"
const N_IN: usize = 31;
const N_OUT: usize = 24;

// Per-frame input vector (31 floats):
// [0..7]   : wave_onehot (tri, saw, tri+saw, pulse, tri+pulse, saw+pulse, tri+saw+pulse, noise)
// [8]      : gate (0 or 1)
// [9]      : pw_norm (0..1)
// [10]     : freq_log_norm (midi_pitch 24..96 -> 0..1)
// [11..15] : filt_mode_onehot (off, LP 0x90, BP 0xA0, HP 0xC0, LP+BP/combo 0xB0+)
// [16]     : cutoff_norm (0..1)
// [17]     : res_norm (0..1)
// [18]     : delta_cutoff (-1..1, t - (t-1))
// [19]     : wave_or_gate_changed (0 or 1)
// [20]     : tick_ms_norm (1x=20ms -> 0.2, 2x=10ms -> 0.1, 4x=5ms -> 0.05)
// [21..24] : att/15, dec/15, sus/15, rel/15
// [25]     : t_norm (t / 15.0)
// [26]     : prev_pw_norm (0..1)
// [27]     : prev_gate (0 or 1)
// [28]     : prev_cut_norm (0..1)
// [29]     : f_reg_noise_norm (0..1)
// [30]     : prev_env (0..1)

fn wave_to_idx(w: u8) -> usize {
    match w & 0xF0 {
        0x10 => 0,
        0x20 => 1,
        0x30 => 2,
        0x40 => 3,
        0x50 => 4,
        0x60 => 5,
        0x70 => 6,
        _ => 7, // 0x80 noise
    }
}

fn fmode_to_idx(m: u8) -> usize {
    match m & 0xF0 {
        0x90 => 1,                      // LP
        0xA0 => 2,                      // BP
        0xC0 => 3,                      // HP
        0xB0 | 0xD0 | 0xE0 | 0xF0 => 4, // LP+BP / multi-mode
        _ => 0,
    }
}

#[allow(clippy::too_many_arguments)]
fn encode_frame_features(
    ctrl: u8,
    pw: u16,
    pitch: f32,
    fmode: u8,
    cut: u8,
    res: u8,
    prev_ctrl: u8,
    prev_cut: u8,
    prev_pw: u16,
    prev_env: f32,
    f_reg: u16,
    tick_ms: f32,
    ad: u8,
    sr_reg: u8,
    t: usize,
) -> [f32; N_IN] {
    let mut x = [0.0f32; N_IN];
    x[wave_to_idx(ctrl)] = 1.0;
    x[8] = if (ctrl & 0x01) != 0 { 1.0 } else { 0.0 };
    x[9] = (pw as f32 / 4095.0).clamp(0.0, 1.0);
    x[10] = ((pitch - 24.0) / 72.0).clamp(0.0, 1.0);
    x[11 + fmode_to_idx(fmode)] = 1.0;
    x[16] = cut as f32 / 255.0;
    x[17] = res as f32 / 15.0;
    x[18] = (cut as f32 - prev_cut as f32) / 255.0;
    x[19] = if ctrl != prev_ctrl { 1.0 } else { 0.0 };
    x[20] = tick_ms / 100.0;
    x[21] = (ad >> 4) as f32 / 15.0;
    x[22] = (ad & 0x0F) as f32 / 15.0;
    x[23] = (sr_reg >> 4) as f32 / 15.0;
    x[24] = (sr_reg & 0x0F) as f32 / 15.0;
    x[25] = t as f32 / 15.0;
    x[26] = (prev_pw as f32 / 4095.0).clamp(0.0, 1.0);
    x[27] = if (prev_ctrl & 0x01) != 0 { 1.0 } else { 0.0 };
    x[28] = prev_cut as f32 / 255.0;
    x[29] = f_reg as f32 / 65535.0;
    x[30] = prev_env.clamp(0.0, 1.0);
    x
}

fn main() -> Result<(), String> {
    let out_path = env::args()
        .nth(1)
        .unwrap_or_else(|| "tools/ml/frame_traj_8580.bin".to_string());
    let n_traj: usize = match env::args().nth(2) {
        Some(s) => s
            .parse::<usize>()
            .map_err(|e| format!("invalid trajectory count '{}': {}", s, e))?,
        None => 50_000,
    };

    let sr: u32 = 24_000;
    let n_frames: usize = 16;
    // Render 17 ticks (8160 samples) so STFT (win_len=960, hop=480) yields 16 frames
    // aligned 1:1 with the 16x24 ERB grid rather than 15 stretched across 16 rows.
    let n_render_frames: usize = n_frames + 1;
    let spf: usize = 480; // 20 ms at 24 kHz (1x)
    let n_out: usize = n_render_frames * spf;
    let cycles_per_frame: i32 = (985_248.4f64 / 50.0).round() as i32;
    let total_rows = u32::try_from(n_traj * n_frames)
        .map_err(|_| "n_traj * n_frames exceeds u32::MAX".to_string())?;

    let cuda = global_cuda_engine().ok_or("CUDA engine required")?;
    if let Some(parent) = Path::new(&out_path).parent() {
        if !parent.as_os_str().is_empty() {
            fs::create_dir_all(parent).map_err(|e| format!("mkdir {}: {}", parent.display(), e))?;
        }
    }
    let file = File::create(&out_path).map_err(|e| format!("create {}: {}", out_path, e))?;
    let mut writer = BufWriter::with_capacity(1 << 20, file);
    writer.write_all(&MAGIC.to_le_bytes()).map_err(|e| e.to_string())?;
    writer.write_all(&total_rows.to_le_bytes()).map_err(|e| e.to_string())?;
    writer.write_all(&(N_IN as u32).to_le_bytes()).map_err(|e| e.to_string())?;
    writer.write_all(&(N_OUT as u32).to_le_bytes()).map_err(|e| e.to_string())?;

    let mut rng = SmallRng::seed_from_u64(0x17A9_8580_u64);
    let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81];
    let fmodes = [0x00u8, 0x91, 0xA1, 0xC1, 0xB1];
    let chunk = 1024usize;
    let t0 = Instant::now();
    let mut done = 0usize;

    while done < n_traj {
        let cur = (n_traj - done).min(chunk);
        let mut jobs = Vec::with_capacity(cur);
        let mut pitches = Vec::with_capacity(cur);
        let mut gates = Vec::with_capacity(cur);
        let mut traj_inputs: Vec<[[f32; N_IN]; 16]> = Vec::with_capacity(cur);

        for _ in 0..cur {
            let pitch = rng.random_range(36..=84i32);
            let f_hz = 440.0f64 * 2.0f64.powf((pitch as f64 - 69.0) / 12.0);
            let freq_reg = ((f_hz * 16_777_216.0 / 985_248.4).round() as u16).max(1);

            let att = rng.random_range(0u8..=4);
            let dec = rng.random_range(2u8..=10);
            let sus = rng.random_range(4u8..=15);
            let rel = rng.random_range(2u8..=9);
            let ad = (att << 4) | dec;
            let sr_reg = (sus << 4) | rel;

            let w_att = if rng.random_bool(0.35) {
                waves[rng.random_range(0..waves.len())]
            } else {
                waves[rng.random_range(0..7)]
            };
            let w_sust = waves[rng.random_range(0..7)];
            let att_end = rng.random_range(1..=3usize);
            let gate_end = rng.random_range(8..=14usize);

            let mut pw = rng.random_range(0x0100u16..=0x0E00u16);
            let pw_step = rng.random_range(-64i32..=64i32);

            let fm = fmodes[rng.random_range(0..fmodes.len())];
            let mut cut = rng.random_range(20u8..=240u8);
            let cut_step = rng.random_range(-16i32..=16i32);
            let res = rng.random_range(0u8..=15u8);

            let mut frame_ctrl = Vec::with_capacity(n_render_frames);
            let mut frame_freq = Vec::with_capacity(n_render_frames);
            let mut frame_pw = Vec::with_capacity(n_render_frames);
            let mut frame_cut = Vec::with_capacity(n_render_frames);
            let mut x_seq = [[0.0f32; N_IN]; 16];

            let mut prev_ctrl = 0u8;
            let mut prev_cut = cut;
            let mut prev_pw = pw;
            let mut env = EnvelopeGeneratorFp::new(false);
            env.reset();
            env.write_attack_decay(ad);
            env.write_sustain_release(sr_reg);

            for (t, dst) in x_seq.iter_mut().take(n_render_frames).enumerate() {
                let base_w = if t < att_end { w_att } else { w_sust };
                let ctrl = if t < gate_end { base_w | 0x01 } else { base_w & 0xFE };
                let f_reg = if (ctrl & 0xF0) == 0x80 {
                    rng.random_range(0x1000u16..=0xF000u16)
                } else {
                    freq_reg
                };

                if t < n_frames {
                    let prev_env = (env.envelope_counter as f32) / 255.0;
                    *dst = encode_frame_features(
                        ctrl,
                        pw,
                        pitch as f32,
                        fm,
                        cut,
                        res,
                        prev_ctrl,
                        prev_cut,
                        prev_pw,
                        prev_env,
                        f_reg,
                        20.0,
                        ad,
                        sr_reg,
                        t,
                    );
                }

                frame_ctrl.push(ctrl);
                frame_freq.push(f_reg);
                frame_pw.push(pw);
                frame_cut.push(cut);

                prev_ctrl = ctrl;
                prev_cut = cut;
                prev_pw = pw;
                env.write_control_reg(ctrl);
                env.clock_n(cycles_per_frame);
                pw = (pw as i32 + pw_step).clamp(0x0040, 0x0FC0) as u16;
                cut = (cut as i32 + cut_step).clamp(0, 255) as u8;
            }

            jobs.push(GpuNoteJob {
                frame_ctrl,
                frame_freq,
                frame_pw,
                frame_ad: vec![ad; n_render_frames],
                frame_sr: vec![sr_reg; n_render_frames],
                frame_cut,
                frame_res: vec![res; n_render_frames],
                frame_fmode: vec![fm; n_render_frames],
                voice_is_filtered: fm != 0,
                trim_test_f0: false,
                ring_mod_ratio: 1.0,
                mod_ratio_end: 0.0,
                mod_sweep_ticks: 0,
            });
            pitches.push(pitch);
            gates.push(Some((gate_end as f64) * 0.020));
            traj_inputs.push(x_seq);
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
                n_frames: n_render_frames,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        )?;

        for (traj, feat) in traj_inputs.iter().take(cur).zip(feats.iter().take(cur)) {
            for (t, row_vals) in traj.iter().take(n_frames).enumerate() {
                for &v in row_vals {
                    writer.write_all(&v.to_le_bytes()).map_err(|e| e.to_string())?;
                }
                let row = t * 24;
                for b in 0..24 {
                    let v = feat.erb_grid_16x24[row + b];
                    writer.write_all(&v.to_le_bytes()).map_err(|e| e.to_string())?;
                }
            }
        }
        done += cur;
        if done == n_traj || (done / chunk).is_multiple_of(10) {
            let dt = t0.elapsed().as_secs_f64().max(1e-6);
            eprintln!("[traj] {}/{} ({:.0} traj/s)", done, n_traj, done as f64 / dt);
        }
    }
    writer.flush().map_err(|e| e.to_string())?;
    eprintln!(
        "Done: {} trajectories ({} frame pairs) in {:.2}s -> {}",
        n_traj,
        n_traj * n_frames,
        t0.elapsed().as_secs_f64(),
        out_path
    );
    Ok(())
}
