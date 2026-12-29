use chipforge_dsp::autotune::{
    eval_single_genome_ex, generate_analytical_seeds, generate_coarse_sweep_candidates_ex,
    optimize_instrument_sa_ex, render_cross_sid_mix, trim_preroll_silence, NoteSample,
    SearchOptions,
};
use chipforge_dsp::cuda_backend::{global_cuda_engine, GpuNoteJob};
use chipforge_dsp::loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use chipforge_dsp::sf2_synth::{load_soundfont_cached, render_sf2_probe, ProbeRenderRequest};
use chipforge_dsp::sid_model::{sanitize_pulsetable, FastGt2SidRenderer, FilterSpec, SidGenome};
use rand::{rngs::SmallRng, RngExt, SeedableRng};
use rayon::prelude::*;
use std::env;
use std::fs::File;
use std::io::{BufReader, BufWriter, Read, Write};
use std::time::Instant;

const MAGIC: u32 = 0x4346_4D4C;
const N_FEAT: usize = 500;
const N_L2_FEAT: usize = 1000;
const N_TGT: usize = 22;
const WAVE_LUT: [u8; 10] = [0x11, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81, 0x17, 0x43];
const FILT_MODES: [u8; 6] = [0x00, 0x90, 0xA0, 0xC0, 0xB0, 0xD0];
const GM_PROGS: [i32; 16] = [0, 4, 6, 11, 16, 19, 24, 33, 40, 48, 56, 65, 73, 80, 81, 88];
const ARP_OFFSETS: [i32; 10] = [0, 0, 3, 4, 5, 7, 12, 15, 19, 24];

#[inline]
fn sanitize_f32(v: f32) -> f32 {
    if v.is_finite() {
        v.clamp(-20.0, 20.0)
    } else {
        0.0
    }
}

fn pack_features(f: &AudioFeatures, midi_pitch: i32) -> [f32; N_FEAT] {
    let mut out = [0.0f32; N_FEAT];
    out[0..384].copy_from_slice(&f.erb_grid_16x24);
    out[384..432].copy_from_slice(&f.sust_fine_spec);
    out[432..444].copy_from_slice(&f.chroma_vec);
    out[444..468].copy_from_slice(&f.att_erb);
    out[468..483].copy_from_slice(&f.early_decay_curve);
    let scalars = [
        f.onset_rise_ms / 100.0,
        f.sust_early_rms,
        f.sust_late_rms,
        f.rel_rms,
        f.rel_late_rms,
        f.early_flatness,
        f.sust_flatness,
        f.early_crest / 10.0,
        f.sust_crest / 10.0,
        f.early_acf,
        f.sust_acf,
        f.att_centroid / 8000.0,
        f.sust_centroid / 8000.0,
        f.centroid_drop / 4000.0,
        f.sust_vib_cents / 100.0,
        f.tonal_strength,
        (midi_pitch as f32 - 60.0) / 24.0,
    ];
    out[483..500].copy_from_slice(&scalars);
    for v in &mut out {
        *v = sanitize_f32(*v);
    }
    out
}

fn build_l2_input(ref_or_mix: &[f32; N_FEAT], l1_feat: &[f32; N_FEAT]) -> [f32; N_L2_FEAT] {
    let mut out = [0.0f32; N_L2_FEAT];
    out[0..N_FEAT].copy_from_slice(ref_or_mix);
    for i in 0..N_FEAT {
        let d = ref_or_mix[i] - l1_feat[i];
        out[N_FEAT + i] = if d.is_finite() { d } else { 0.0 };
    }
    out
}

fn decode_target(tgt: &[f32; N_TGT]) -> (SidGenome, FilterSpec, f32, u8) {
    let wave_cls = (tgt[0].round() as isize).clamp(0, 9) as usize;
    let att = (tgt[1].clamp(0.0, 1.0) * 15.0).round() as u8;
    let dec = (tgt[2].clamp(0.0, 1.0) * 15.0).round() as u8;
    let sus = (tgt[3].clamp(0.0, 1.0) * 15.0).round() as u8;
    let rel = (tgt[4].clamp(0.0, 1.0) * 15.0).round() as u8;
    let ad = (att << 4) | dec;
    let sr = (sus << 4) | rel;
    let pt_init =
        (256.0f32 + tgt[5].clamp(0.0, 1.0) * ((0x0F00 - 0x0100) as f32)).round() as u16;
    let pt_att_delta_i = (tgt[6].clamp(-1.0, 1.0) * 32.0).round() as i32;
    let has_vib = if tgt[7] >= 0.5 { 1u8 } else { 0u8 };
    let ring_mod_ratio = (0.5 + tgt[8].clamp(0.0, 1.0) * 2.5).clamp(0.5, 3.0);
    let filt_cls = (tgt[9].round() as isize).clamp(0, 5) as usize;
    let filt_cutoff = (tgt[10].clamp(0.0, 1.0) * 255.0).round().clamp(4.0, 255.0) as u8;
    let filt_res = (tgt[11].clamp(0.0, 1.0) * 15.0).round() as u8;
    let filt_env_ticks = (tgt[12].clamp(0.0, 1.0) * 40.0).round() as u8;
    let filt_env_step = (tgt[13].clamp(-1.0, 1.0) * 16.0).round().clamp(-16.0, 16.0) as i8;
    let att_wave_cls = (tgt[14].round() as isize).clamp(0, 9) as usize;
    let att_ticks = (tgt[15].clamp(0.0, 1.0) * 4.0).round() as u8;
    let mid_wave_cls = (tgt[16].round() as isize).clamp(0, 9) as usize;
    let mid_note_delta = (tgt[17].clamp(0.0, 1.0) * 36.0).round() as i32 - 12;
    let mid_note_off = mid_note_delta.clamp(0, 24) as u8;
    let mid_ticks = (tgt[18].clamp(0.0, 1.0) * 6.0).round() as u8;
    let wt_loop_flag = tgt[19] >= 0.5;
    let detune_cents = tgt[20].clamp(-1.0, 1.0) * 25.0;
    let layer_vol = (tgt[21].clamp(0.0, 1.0) * 15.0).round().clamp(1.0, 15.0) as u8;

    let (pt_att_ticks, pt_att_delta) = if pt_att_delta_i != 0 {
        (4, pt_att_delta_i as i8)
    } else {
        (0, 0)
    };
    let (vibdelay, vib_cmp, vib_shift) = if has_vib != 0 {
        (14, 4, 4)
    } else {
        (0, 0, 0)
    };
    let mut g = SidGenome {
        ad,
        sr,
        gatetimer: 2,
        firstwave: 0xFF,
        pt_init,
        pt_att_ticks,
        pt_att_delta,
        has_vib,
        vibdelay,
        vib_cmp,
        vib_shift,
        ring_mod_ratio,
        max_gate_sec: -1.0,
        dur_rows: -1,
        wt_wave: [0u8; 16],
        wt_note: [0u8; 16],
        ..Default::default()
    };

    let has_att = att_ticks > 0 && (att_wave_cls != wave_cls || mid_ticks > 0);
    let has_mid = mid_ticks > 0;
    let mut row = 0usize;
    if has_att {
        g.wt_wave[row] = WAVE_LUT[att_wave_cls];
        g.wt_note[row] = 0x00;
        row += 1;
        g.wt_wave[row] = att_ticks;
        g.wt_note[row] = 0x00;
        row += 1;
    }
    if has_mid {
        g.wt_wave[row] = WAVE_LUT[mid_wave_cls];
        g.wt_note[row] = mid_note_off;
        row += 1;
        g.wt_wave[row] = mid_ticks;
        g.wt_note[row] = 0x00;
        row += 1;
    }
    g.wt_wave[row] = WAVE_LUT[wave_cls];
    g.wt_note[row] = 0x00;
    row += 1;

    g.wt_len = row as u8;
    g.wt_loop = if wt_loop_flag && g.wt_len >= 2 { 0 } else { -1 };
    sanitize_pulsetable(&mut g);

    let f = if filt_cls == 0 {
        FilterSpec::default()
    } else {
        FilterSpec {
            filt_enabled: 1,
            filt_mode: FILT_MODES[filt_cls],
            filt_cutoff,
            filt_res,
            filt_voice_mask: 0x01,
            filt_env_ticks: if filt_env_step != 0 {
                filt_env_ticks
            } else {
                0
            },
            filt_env_step,
            filt_env_start: filt_cutoff,
            ..FilterSpec::default()
        }
    };

    (g, f, detune_cents, layer_vol)
}

fn compute_filter_frames_raw_local(
    fs: Option<&FilterSpec>,
    is_6581: bool,
    n_frames: usize,
) -> (Vec<u8>, Vec<u8>, Vec<u8>) {
    let fs = match fs {
        Some(f) if f.filt_enabled != 0 => f,
        _ => {
            return (
                vec![0xFF; n_frames],
                vec![0; n_frames],
                vec![0x90; n_frames],
            );
        }
    };

    let f_mask = fs.filt_voice_mask & 0x0F;
    let mut f_mode = fs.filt_mode & 0xF0;
    if (f_mode & 0x70) == 0 {
        f_mode = 0x90;
    } else {
        f_mode |= 0x80;
    }
    f_mode |= f_mask;
    let f_res = fs.filt_res.min(15);
    let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
    let f_cut = fs.filt_cutoff.clamp(cut_floor, 0xFF);

    if fs.ft_len == 0 && fs.filt_stage2_delay > 0 {
        let s1_bypass = (fs.filt_mode & 0x70) == 0;
        let s1_fmode = if s1_bypass { 0x00 } else { f_mode };
        let s2_bypass = (fs.filt_stage2_mode & 0x70) == 0;
        let s2_fmode = if s2_bypass {
            0x00
        } else {
            0x80 | (fs.filt_stage2_mode & 0x70) | f_mask
        };
        let s2_res = (fs.filt_stage2_res_mask >> 4) & 0x0F;
        let s2_cut = fs.filt_stage2_cutoff.clamp(cut_floor, 0xFF);
        let delay_f = (fs.filt_stage2_delay as usize).clamp(1, 32).min(n_frames);
        let mut frame_cut = vec![f_cut; n_frames];
        let mut frame_res = vec![f_res; n_frames];
        let mut frame_fmode = vec![s1_fmode; n_frames];
        for f in delay_f..n_frames {
            frame_cut[f] = s2_cut;
            frame_res[f] = s2_res;
            frame_fmode[f] = s2_fmode;
        }
        return (frame_cut, frame_res, frame_fmode);
    }

    if fs.ft_len == 0 && fs.filt_env_ticks > 0 && fs.filt_env_step != 0 {
        let env_start = fs.filt_env_start as i32;
        let env_step = fs.filt_env_step as i32;
        let sweep_n = (fs.filt_env_ticks as usize).clamp(1, 127).min(n_frames);
        let mut frame_cut = vec![f_cut; n_frames];
        for (f, slot) in frame_cut.iter_mut().take(sweep_n).enumerate() {
            *slot = (env_start + (f as i32) * env_step).clamp(0, 255) as u8;
        }
        return (frame_cut, vec![f_res; n_frames], vec![f_mode; n_frames]);
    }

    if fs.ft_len == 0
        && (fs.filt_env_ticks == 0 || fs.filt_env_delta == 0)
        && (fs.filt_lfo_ticks == 0 || fs.filt_lfo_speed == 0)
    {
        return (
            vec![f_cut; n_frames],
            vec![f_res; n_frames],
            vec![f_mode; n_frames],
        );
    }

    let (ft_l, ft_r) = FastGt2SidRenderer::build_temp_ftbl_static(fs, is_6581, 60);
    let mut c_ft_ptr: usize = if !ft_l.is_empty() { 1 } else { 0 };
    let mut c_filttime: u8 = 0;
    let mut c_filt_cutoff: u8 = f_cut;
    let mut c_filt_res: u8 = f_res;
    let mut c_filt_mode: u8 = f_mode;

    let mut frame_cut = Vec::with_capacity(n_frames);
    let mut frame_res = Vec::with_capacity(n_frames);
    let mut frame_fmode = Vec::with_capacity(n_frames);

    for _ in 0..n_frames {
        if c_ft_ptr >= 1 && c_ft_ptr <= ft_l.len() {
            if ft_l[c_ft_ptr - 1] == 0xFF {
                c_ft_ptr = ft_r[c_ft_ptr - 1] as usize;
            }
            if c_ft_ptr >= 1 && c_ft_ptr <= ft_l.len() {
                if c_filttime == 0 {
                    let b_l = ft_l[c_ft_ptr - 1];
                    if b_l >= 0x80 && b_l != 0xFF {
                        c_filt_mode = b_l & 0xF0;
                        c_filt_res = (ft_r[c_ft_ptr - 1] >> 4) & 0x0F;
                        c_ft_ptr += 1;
                        if c_ft_ptr <= ft_l.len() && ft_l[c_ft_ptr - 1] == 0x00 {
                            c_filt_cutoff = ft_r[c_ft_ptr - 1];
                            c_ft_ptr += 1;
                        }
                    } else if b_l == 0x00 {
                        c_filt_cutoff = ft_r[c_ft_ptr - 1];
                        c_ft_ptr += 1;
                    } else if b_l < 0x80 {
                        c_filttime = b_l;
                    }
                }
                if c_filttime > 0 && c_ft_ptr >= 1 && c_ft_ptr <= ft_l.len() {
                    c_filt_cutoff = c_filt_cutoff.wrapping_add(ft_r[c_ft_ptr - 1]);
                    c_filttime -= 1;
                    if c_filttime == 0 {
                        c_ft_ptr += 1;
                    }
                }
            }
        }
        frame_cut.push(c_filt_cutoff);
        frame_res.push(c_filt_res);
        frame_fmode.push(c_filt_mode);
    }
    (frame_cut, frame_res, frame_fmode)
}

fn build_gpu_job(
    renderer: &FastGt2SidRenderer,
    g: &SidGenome,
    f: &FilterSpec,
    pitch: i32,
    gate_sec: f64,
    total_sec: f64,
    detune_cents: f32,
) -> GpuNoteJob {
    let vf = renderer.build_voice_frames_ex(
        g,
        pitch,
        gate_sec,
        1.0,
        1,
        true,
        None,
        Some(total_sec),
        detune_cents,
    );
    let voice_is_filtered = f.filt_enabled != 0 && (f.filt_voice_mask & 0x01) != 0;
    let f_opt = if voice_is_filtered { Some(f) } else { None };
    let (frame_cut, frame_res, frame_fmode) =
        compute_filter_frames_raw_local(f_opt, renderer.is_6581, vf.n_frames);
    GpuNoteJob {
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
        ring_mod_ratio: g.ring_mod_ratio,
        mod_ratio_end: g.mod_ratio_end,
        mod_sweep_ticks: g.mod_sweep_ticks,
    }
}

fn align_decoded_patch(mut tgt: [f32; N_TGT], rng: &mut SmallRng) -> ([f32; N_TGT], SidGenome, FilterSpec, i32) {
    let (g, f, _, _) = decode_target(&tgt);
    tgt[5] = ((g.pt_init as f32 - 256.0) / ((0x0F00 - 0x0100) as f32)).clamp(0.0, 1.0);
    tgt[6] = (g.pt_att_delta as f32 / 32.0).clamp(-1.0, 1.0);
    let midi_pitch = rng.random_range(48..=76i32);
    (tgt, g, f, midi_pitch)
}

fn sample_random_patch(rng: &mut SmallRng) -> ([f32; N_TGT], SidGenome, FilterSpec, i32) {
    let wave_cls = rng.random_range(0..10usize);
    let att = rng.random_range(0..=15u8);
    let dec = rng.random_range(0..=15u8);
    let sus = rng.random_range(0..=15u8);
    let rel = rng.random_range(0..=15u8);
    let pw_norm: f32 = rng.random_range(0.0f32..=1.0f32);
    let pt_att_delta_norm: f32 = if rng.random_bool(0.5) {
        rng.random_range(-1.0f32..=1.0f32)
    } else {
        0.0
    };
    let has_vib: f32 = if rng.random_bool(0.25) { 1.0 } else { 0.0 };
    let ring_mod_norm: f32 = rng.random_range(0.0f32..=1.0f32);

    let filt_cls = if rng.random_bool(0.35) {
        0usize
    } else {
        rng.random_range(1..6usize)
    };
    let filt_cutoff_norm: f32 = rng.random_range((4.0 / 255.0)..=1.0f32);
    let filt_res_norm: f32 = rng.random_range(0..=15u8) as f32 / 15.0;
    let filt_env_step_i: i32 = if filt_cls != 0 && rng.random_bool(0.5) {
        rng.random_range(-16..=16)
    } else {
        0
    };
    let filt_env_ticks_i: i32 = if filt_env_step_i != 0 {
        rng.random_range(1..=40)
    } else {
        0
    };

    let (mid_wave_cls, mid_note_off, mid_ticks) = if rng.random_bool(0.35) {
        let mw = rng.random_range(0..10usize);
        let mo = if rng.random_bool(0.75) {
            ARP_OFFSETS[rng.random_range(0..ARP_OFFSETS.len())]
        } else {
            rng.random_range(0..=24i32)
        };
        let mt = rng.random_range(1..=6u8);
        (mw, mo, mt)
    } else {
        (wave_cls, 0i32, 0u8)
    };

    let (att_wave_cls, att_ticks) = if rng.random_bool(0.45) {
        let aw = rng.random_range(0..10usize);
        let at = if aw != wave_cls || mid_ticks > 0 {
            rng.random_range(1..=4u8)
        } else {
            0u8
        };
        (aw, at)
    } else {
        (wave_cls, 0u8)
    };

    let has_multi_wt = (att_ticks > 0 && (att_wave_cls != wave_cls || mid_ticks > 0)) || mid_ticks > 0;
    let wt_loop_flag: f32 = if has_multi_wt && rng.random_bool(0.30) {
        1.0
    } else {
        0.0
    };

    let tgt = [
        wave_cls as f32,
        att as f32 / 15.0,
        dec as f32 / 15.0,
        sus as f32 / 15.0,
        rel as f32 / 15.0,
        pw_norm,
        pt_att_delta_norm,
        has_vib,
        ring_mod_norm,
        filt_cls as f32,
        if filt_cls == 0 { 0.0 } else { filt_cutoff_norm },
        if filt_cls == 0 { 0.0 } else { filt_res_norm },
        filt_env_ticks_i as f32 / 40.0,
        filt_env_step_i as f32 / 16.0,
        att_wave_cls as f32,
        att_ticks as f32 / 4.0,
        mid_wave_cls as f32,
        (mid_note_off as f32 + 12.0) / 36.0,
        mid_ticks as f32 / 6.0,
        wt_loop_flag,
        0.0,
        1.0,
    ];

    align_decoded_patch(tgt, rng)
}

fn sample_from_prior(
    priors: &[[f32; N_TGT]],
    rng: &mut SmallRng,
) -> ([f32; N_TGT], SidGenome, FilterSpec, i32) {
    let mut tgt = priors[rng.random_range(0..priors.len())];
    const MUT_FIELDS: [usize; 6] = [1, 2, 3, 4, 5, 10];
    let n_mut = rng.random_range(1..=3usize);
    for _ in 0..n_mut {
        let idx = MUT_FIELDS[rng.random_range(0..MUT_FIELDS.len())];
        let delta: f32 = rng.random_range(-0.15f32..=0.15f32);
        tgt[idx] = (tgt[idx] + delta).clamp(0.0, 1.0);
    }
    tgt[20] = 0.0;
    tgt[21] = 1.0;
    align_decoded_patch(tgt, rng)
}

fn sample_patch(
    priors_opt: Option<&[[f32; N_TGT]]>,
    rng: &mut SmallRng,
) -> ([f32; N_TGT], SidGenome, FilterSpec, i32) {
    if let Some(priors) = priors_opt {
        if !priors.is_empty() && rng.random_bool(0.5) {
            return sample_from_prior(priors, rng);
        }
    }
    sample_random_patch(rng)
}

fn write_u32_le(w: &mut impl Write, v: u32) -> Result<(), String> {
    w.write_all(&v.to_le_bytes())
        .map_err(|e| format!("write u32 failed: {}", e))
}

fn write_f32_le(w: &mut impl Write, v: f32) -> Result<(), String> {
    w.write_all(&v.to_le_bytes())
        .map_err(|e| format!("write f32 failed: {}", e))
}

fn read_u32_le(r: &mut impl Read) -> Result<u32, String> {
    let mut buf = [0u8; 4];
    r.read_exact(&mut buf)
        .map_err(|e| format!("read u32 failed: {}", e))?;
    Ok(u32::from_le_bytes(buf))
}

fn read_i32_le(r: &mut impl Read) -> Result<i32, String> {
    let mut buf = [0u8; 4];
    r.read_exact(&mut buf)
        .map_err(|e| format!("read i32 failed: {}", e))?;
    Ok(i32::from_le_bytes(buf))
}

fn read_f32_le(r: &mut impl Read) -> Result<f32, String> {
    let mut buf = [0u8; 4];
    r.read_exact(&mut buf)
        .map_err(|e| format!("read f32 failed: {}", e))?;
    Ok(f32::from_le_bytes(buf))
}

fn load_priors_bin(path: &str) -> Result<Vec<[f32; N_TGT]>, String> {
    let file = File::open(path).map_err(|e| format!("open {}: {}", path, e))?;
    let mut reader = BufReader::new(file);
    let magic = read_u32_le(&mut reader)?;
    if magic != MAGIC {
        return Err(format!(
            "Invalid magic 0x{:08X} in {} (expected 0x{:08X})",
            magic, path, MAGIC
        ));
    }
    let count = read_u32_le(&mut reader)? as usize;
    let col2 = read_u32_le(&mut reader)?;
    let n_tgt = read_u32_le(&mut reader)? as usize;
    if col2 != 0 {
        return Err(format!("Expected header[2] == 0 in {}, found {}", path, col2));
    }
    if n_tgt != N_TGT {
        return Err(format!(
            "Expected {} targets in {}, found {}",
            N_TGT, path, n_tgt
        ));
    }
    let mut priors = Vec::with_capacity(count);
    for _ in 0..count {
        let mut t = [0.0f32; N_TGT];
        for slot in &mut t {
            *slot = read_f32_le(&mut reader)?;
        }
        priors.push(t);
    }
    Ok(priors)
}

type TargetPredMatrix = (usize, Vec<Vec<[f32; N_TGT]>>);

fn load_preds_bin(path: &str) -> Result<TargetPredMatrix, String> {
    let file = File::open(path).map_err(|e| format!("open {}: {}", path, e))?;
    let mut reader = BufReader::new(file);

    let magic = read_u32_le(&mut reader)?;
    if magic != MAGIC {
        return Err(format!(
            "Invalid magic 0x{:08X} in {} (expected 0x{:08X})",
            magic, path, MAGIC
        ));
    }
    let n_inst = read_u32_le(&mut reader)? as usize;
    let k = read_u32_le(&mut reader)? as usize;
    let n_tgt = read_u32_le(&mut reader)? as usize;

    if n_inst != GM_PROGS.len() {
        return Err(format!(
            "Expected {} instruments in {}, found {}",
            GM_PROGS.len(),
            path,
            n_inst
        ));
    }
    if n_tgt != N_TGT {
        return Err(format!(
            "Expected {} targets in {}, found {}",
            N_TGT, path, n_tgt
        ));
    }
    if k == 0 {
        return Err(format!("k must be >= 1 in {}", path));
    }

    let mut preds = vec![vec![[0.0f32; N_TGT]; k]; n_inst];
    for inst_preds in &mut preds {
        for cand in inst_preds {
            for slot in cand {
                *slot = read_f32_le(&mut reader)?;
            }
        }
    }
    Ok((k, preds))
}

fn cmd_gen(out_bin: &str, count: usize, priors_path: Option<&str>) -> Result<(), String> {
    let sr: u32 = 24_000;
    let gate_sec: f64 = 0.80;
    let total_sec: f64 = 1.24;
    let n_frames: usize = 62;
    let spf: usize = 480;
    let n_out: usize = 29_760;
    let chunk_size: usize = 1024;

    let priors = match priors_path {
        Some(p) => {
            let loaded = load_priors_bin(p)?;
            eprintln!("[gen] Loaded {} HVSC priors from {}", loaded.len(), p);
            Some(loaded)
        }
        None => None,
    };
    let priors_slice = priors.as_deref();

    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let cuda = global_cuda_engine().expect("CUDA required");

    let file = File::create(out_bin).map_err(|e| format!("create {}: {}", out_bin, e))?;
    let mut writer = BufWriter::with_capacity(1 << 20, file);
    write_u32_le(&mut writer, MAGIC)?;
    write_u32_le(&mut writer, count as u32)?;
    write_u32_le(&mut writer, N_FEAT as u32)?;
    write_u32_le(&mut writer, N_TGT as u32)?;

    let mut rng = SmallRng::seed_from_u64(0x1364_2026_u64);
    let t0 = Instant::now();
    let mut done = 0usize;

    while done < count {
        let cur = (count - done).min(chunk_size);
        let mut tgts: Vec<[f32; N_TGT]> = Vec::with_capacity(cur);
        let mut jobs: Vec<GpuNoteJob> = Vec::with_capacity(cur);
        let mut pitches: Vec<i32> = Vec::with_capacity(cur);
        let mut gates: Vec<Option<f64>> = Vec::with_capacity(cur);

        for _ in 0..cur {
            let (tgt, g, f, pitch) = sample_patch(priors_slice, &mut rng);
            jobs.push(build_gpu_job(&renderer, &g, &f, pitch, gate_sec, total_sec, 0.0));
            tgts.push(tgt);
            pitches.push(pitch);
            gates.push(Some(gate_sec));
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

        for i in 0..cur {
            let packed = pack_features(&feats[i], pitches[i]);
            for &v in &packed {
                write_f32_le(&mut writer, v)?;
            }
            for &v in &tgts[i] {
                write_f32_le(&mut writer, v)?;
            }
        }

        done += cur;
        if done == count || (done / chunk_size).is_multiple_of(10) {
            let dt = t0.elapsed().as_secs_f64().max(1e-6);
            eprintln!(
                "[gen] {}/{} ({:.1}%) - {:.0} patches/s",
                done,
                count,
                100.0 * (done as f64) / (count.max(1) as f64),
                done as f64 / dt
            );
        }
    }

    writer
        .flush()
        .map_err(|e| format!("flush {}: {}", out_bin, e))?;
    Ok(())
}

fn cmd_gen_layer2(out_bin: &str, count: usize, priors_path: Option<&str>) -> Result<(), String> {
    let sr: u32 = 24_000;
    let gate_sec: f64 = 0.80;
    let total_sec: f64 = 1.24;
    let n_frames: usize = 62;
    let spf: usize = 480;
    let n_out: usize = 29_760;
    let batch_pairs: usize = 512;

    let priors = match priors_path {
        Some(p) => {
            let loaded = load_priors_bin(p)?;
            eprintln!("[gen-layer2] Loaded {} HVSC priors from {}", loaded.len(), p);
            Some(loaded)
        }
        None => None,
    };
    let priors_slice = priors.as_deref();

    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let cuda = global_cuda_engine().expect("CUDA required");

    let file = File::create(out_bin).map_err(|e| format!("create {}: {}", out_bin, e))?;
    let mut writer = BufWriter::with_capacity(1 << 20, file);
    write_u32_le(&mut writer, MAGIC)?;
    write_u32_le(&mut writer, count as u32)?;
    write_u32_le(&mut writer, N_L2_FEAT as u32)?;
    write_u32_le(&mut writer, N_TGT as u32)?;

    let mut rng = SmallRng::seed_from_u64(0x1365_2026_u64);
    let t0 = Instant::now();
    let mut done = 0usize;

    while done < count {
        let cur = (count - done).min(batch_pairs);
        let mut l1_jobs: Vec<GpuNoteJob> = Vec::with_capacity(cur);
        let mut l2_jobs: Vec<GpuNoteJob> = Vec::with_capacity(cur);
        let mut l2_tgts: Vec<[f32; N_TGT]> = Vec::with_capacity(cur);
        let mut pitches: Vec<i32> = Vec::with_capacity(cur);
        let mut gates: Vec<Option<f64>> = Vec::with_capacity(cur);
        let mut vol2s: Vec<u8> = Vec::with_capacity(cur);

        for _ in 0..cur {
            let (_, g1, f1, pitch) = sample_patch(priors_slice, &mut rng);
            let (mut tgt2, g2, f2, _) = sample_patch(priors_slice, &mut rng);
            let detune2: f32 = rng.random_range(-25.0f32..=25.0f32);
            let vol2: u8 = rng.random_range(4..=15u8);
            tgt2[20] = (detune2 / 25.0).clamp(-1.0, 1.0);
            tgt2[21] = (vol2 as f32 / 15.0).clamp(0.0, 1.0);

            l1_jobs.push(build_gpu_job(&renderer, &g1, &f1, pitch, gate_sec, total_sec, 0.0));
            l2_jobs.push(build_gpu_job(&renderer, &g2, &f2, pitch, gate_sec, total_sec, detune2));
            l2_tgts.push(tgt2);
            pitches.push(pitch);
            gates.push(Some(gate_sec));
            vol2s.push(vol2);
        }

        let cfg_l2 = chipforge_dsp::cuda_backend::FusedBatchConfig {
            sample_rate: sr,
            is_6581: false,
            aa_decimation: false,
            n_frames,
            samples_per_frame: spf,
            n_out_samples: n_out,
            peak_norm: true,
        };
        let l1_feats = cuda.render_fused_features_batch(
            &l1_jobs,
            &pitches,
            &gates,
            None,
            cfg_l2,
        )?;

        let mut both_jobs = Vec::with_capacity(cur * 2);
        both_jobs.extend(l1_jobs);
        both_jobs.extend(l2_jobs);

        let (wavs, eps, _) = cuda.render_fused_batch(
            &both_jobs,
            cfg_l2,
        )?;

        let rows: Vec<[f32; N_L2_FEAT]> = (0..cur)
            .into_par_iter()
            .map(|i| {
                let w1 = &wavs[i];
                let w2 = &wavs[cur + i];
                let g2 = (vol2s[i] as f32) / 15.0;
                let inv_g = 1.0f32 / (1.0f32 + g2);
                let n = w1.len().min(w2.len());
                let mut mix = Vec::with_capacity(n);
                let mut peak = 0.0f32;
                for j in 0..n {
                    let v = (w1[j] + w2[j] * g2) * inv_g;
                    let av = v.abs();
                    if av > peak {
                        peak = av;
                    }
                    mix.push(v);
                }
                if peak > 1.0 {
                    let inv_p = 1.0 / peak;
                    for v in &mut mix {
                        *v *= inv_p;
                    }
                }
                let ep_max = eps[i].max(eps[cur + i]);
                let mix_feat = compute_audio_features(&mix, sr, pitches[i], Some(gate_sec), ep_max);
                let mix_packed = pack_features(&mix_feat, pitches[i]);
                let l1_packed = pack_features(&l1_feats[i], pitches[i]);
                build_l2_input(&mix_packed, &l1_packed)
            })
            .collect();

        for i in 0..cur {
            for &v in &rows[i] {
                write_f32_le(&mut writer, v)?;
            }
            for &v in &l2_tgts[i] {
                write_f32_le(&mut writer, v)?;
            }
        }

        done += cur;
        if done == count || (done / batch_pairs).is_multiple_of(10) {
            let dt = t0.elapsed().as_secs_f64().max(1e-6);
            eprintln!(
                "[gen-layer2] {}/{} ({:.1}%) - {:.0} pairs/s",
                done,
                count,
                100.0 * (done as f64) / (count.max(1) as f64),
                done as f64 / dt
            );
        }
    }

    writer
        .flush()
        .map_err(|e| format!("flush {}: {}", out_bin, e))?;
    Ok(())
}

fn render_sf2_prog_features(sf2_path: &str, prog: i32) -> Result<(AudioFeatures, f64), String> {
    let sr: u32 = 24_000;
    let midi_pitch: i32 = 60;
    let gate_sec: f32 = 0.80;
    let total_sec: f32 = 1.24;
    let progs = [prog];
    let mut req = ProbeRenderRequest::normalized(
        sf2_path,
        &progs,
        midi_pitch,
        gate_sec,
        total_sec,
        sr,
        false,
    );
    req.velocity = 100;
    let wav = render_sf2_probe(&req)?;
    let trimmed = trim_preroll_silence(&wav, sr);
    let trim_sec = wav.len().saturating_sub(trimmed.len()) as f64 / (sr as f64);
    let eff_gate = (gate_sec as f64 - trim_sec).max(0.05);
    let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    let feat = compute_audio_features(trimmed, sr, midi_pitch, Some(eff_gate), peak);
    Ok((feat, eff_gate))
}

fn cmd_dump_sf2(sf2_path: &str, out_bin: &str) -> Result<(), String> {
    let file = File::create(out_bin).map_err(|e| format!("create {}: {}", out_bin, e))?;
    let mut writer = BufWriter::new(file);
    write_u32_le(&mut writer, MAGIC)?;
    write_u32_le(&mut writer, GM_PROGS.len() as u32)?;
    write_u32_le(&mut writer, N_FEAT as u32)?;
    write_u32_le(&mut writer, 0)?;

    for &prog in &GM_PROGS {
        let (feat, _) = render_sf2_prog_features(sf2_path, prog)?;
        let packed = pack_features(&feat, 60);
        for &v in &packed {
            write_f32_le(&mut writer, v)?;
        }
    }

    writer
        .flush()
        .map_err(|e| format!("flush {}: {}", out_bin, e))?;
    println!("Wrote {} GM program feature vectors to {}", GM_PROGS.len(), out_bin);
    Ok(())
}

struct Sf2Spec {
    gm_prog: i32,
    midi_pitch: i32,
    gate_sec: f32,
    velocity: u32,
    sf2_id: u32,
    weight: f32,
    tgt: [f32; N_TGT],
}

fn cmd_dump_sf2_specs(
    ms_sf2: &str,
    fr_sf2: &str,
    specs_bin: &str,
    out_dataset_bin: &str,
) -> Result<(), String> {
    let file = File::open(specs_bin).map_err(|e| format!("open {}: {}", specs_bin, e))?;
    let mut reader = BufReader::new(file);

    let magic = read_u32_le(&mut reader)?;
    if magic != MAGIC {
        return Err(format!(
            "Invalid magic 0x{:08X} in {} (expected 0x{:08X})",
            magic, specs_bin, MAGIC
        ));
    }
    let count = read_u32_le(&mut reader)? as usize;
    let col2 = read_u32_le(&mut reader)?;
    let n_tgt = read_u32_le(&mut reader)? as usize;
    if col2 != 0 {
        return Err(format!(
            "Expected header[2] == 0 in {}, found {}",
            specs_bin, col2
        ));
    }
    if n_tgt != N_TGT {
        return Err(format!(
            "Expected {} targets in {}, found {}",
            N_TGT, specs_bin, n_tgt
        ));
    }

    let mut specs = Vec::with_capacity(count);
    for _ in 0..count {
        let gm_prog = read_i32_le(&mut reader)?;
        let midi_pitch = read_i32_le(&mut reader)?;
        let gate_sec = read_f32_le(&mut reader)?;
        let velocity = read_u32_le(&mut reader)?;
        let sf2_id = read_u32_le(&mut reader)?;
        let weight = read_f32_le(&mut reader)?;
        let mut tgt = [0.0f32; N_TGT];
        for slot in &mut tgt {
            *slot = read_f32_le(&mut reader)?;
        }
        specs.push(Sf2Spec {
            gm_prog,
            midi_pitch,
            gate_sec,
            velocity,
            sf2_id,
            weight,
            tgt,
        });
    }

    let _ = load_soundfont_cached(ms_sf2)?;
    let _ = load_soundfont_cached(fr_sf2)?;

    let sr: u32 = 24_000;
    let t0 = Instant::now();
    type DatasetRow = ([f32; N_FEAT], [f32; N_TGT], f32);
    let rows: Result<Vec<DatasetRow>, String> = specs
        .into_par_iter()
        .map(|s| {
            let sf2_path = if s.sf2_id == 0 { ms_sf2 } else { fr_sf2 };
            let progs = [s.gm_prog];
            let mut req = ProbeRenderRequest::normalized(
                sf2_path,
                &progs,
                s.midi_pitch,
                s.gate_sec,
                1.24,
                sr,
                false,
            );
            req.velocity = s.velocity as u8;
            let wav = render_sf2_probe(&req)?;
            let trimmed = trim_preroll_silence(&wav, sr);
            let trim_sec = wav.len().saturating_sub(trimmed.len()) as f64 / (sr as f64);
            let eff_gate = (s.gate_sec as f64 - trim_sec).max(0.05);
            let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
            let feat = compute_audio_features(trimmed, sr, s.midi_pitch, Some(eff_gate), peak);
            let packed = pack_features(&feat, s.midi_pitch);
            Ok((packed, s.tgt, s.weight))
        })
        .collect();
    let rows = rows?;

    let out_file =
        File::create(out_dataset_bin).map_err(|e| format!("create {}: {}", out_dataset_bin, e))?;
    let mut writer = BufWriter::with_capacity(1 << 20, out_file);
    write_u32_le(&mut writer, MAGIC)?;
    write_u32_le(&mut writer, rows.len() as u32)?;
    write_u32_le(&mut writer, N_FEAT as u32)?;
    write_u32_le(&mut writer, (N_TGT + 1) as u32)?;

    for (feat, tgt, w) in &rows {
        for &v in feat {
            write_f32_le(&mut writer, v)?;
        }
        for &v in tgt {
            write_f32_le(&mut writer, v)?;
        }
        write_f32_le(&mut writer, *w)?;
    }

    writer
        .flush()
        .map_err(|e| format!("flush {}: {}", out_dataset_bin, e))?;
    eprintln!(
        "[dump-sf2-specs] Wrote {} feature/target/weight rows to {} in {:.2}s",
        rows.len(),
        out_dataset_bin,
        t0.elapsed().as_secs_f64()
    );
    Ok(())
}

struct Layer2Spec {
    gm_prog: i32,
    midi_pitch: i32,
    gate_sec: f32,
    velocity: u32,
    weight: f32,
    t0: [f32; N_TGT],
    t1: [f32; N_TGT],
}

fn cmd_dump_layer2_specs(
    ms_sf2: &str,
    specs_bin: &str,
    out_dataset_bin: &str,
) -> Result<(), String> {
    let file = File::open(specs_bin).map_err(|e| format!("open {}: {}", specs_bin, e))?;
    let mut reader = BufReader::new(file);

    let magic = read_u32_le(&mut reader)?;
    if magic != MAGIC {
        return Err(format!(
            "Invalid magic 0x{:08X} in {} (expected 0x{:08X})",
            magic, specs_bin, MAGIC
        ));
    }
    let count = read_u32_le(&mut reader)? as usize;
    let col2 = read_u32_le(&mut reader)?;
    let n_tgt = read_u32_le(&mut reader)? as usize;
    if col2 != 0 {
        return Err(format!(
            "Expected header[2] == 0 in {}, found {}",
            specs_bin, col2
        ));
    }
    if n_tgt != N_TGT {
        return Err(format!(
            "Expected {} targets in {}, found {}",
            N_TGT, specs_bin, n_tgt
        ));
    }

    let mut specs = Vec::with_capacity(count);
    for _ in 0..count {
        let gm_prog = read_i32_le(&mut reader)?;
        let midi_pitch = read_i32_le(&mut reader)?;
        let gate_sec = read_f32_le(&mut reader)?;
        let velocity = read_u32_le(&mut reader)?;
        let weight = read_f32_le(&mut reader)?;
        let mut t0 = [0.0f32; N_TGT];
        for slot in &mut t0 {
            *slot = read_f32_le(&mut reader)?;
        }
        let mut t1 = [0.0f32; N_TGT];
        for slot in &mut t1 {
            *slot = read_f32_le(&mut reader)?;
        }
        specs.push(Layer2Spec {
            gm_prog,
            midi_pitch,
            gate_sec,
            velocity,
            weight,
            t0,
            t1,
        });
    }

    let _ = load_soundfont_cached(ms_sf2)?;
    let sr: u32 = 24_000;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);
    let t_start = Instant::now();

    type L2DatasetRow = ([f32; N_L2_FEAT], [f32; N_TGT], f32);
    let rows: Result<Vec<L2DatasetRow>, String> = specs
        .into_par_iter()
        .map(|s| {
            let progs = [s.gm_prog];
            let mut req = ProbeRenderRequest::normalized(
                ms_sf2,
                &progs,
                s.midi_pitch,
                s.gate_sec,
                1.24,
                sr,
                false,
            );
            req.velocity = s.velocity as u8;
            let wav = render_sf2_probe(&req)?;
            let trimmed = trim_preroll_silence(&wav, sr);
            let trim_sec = wav.len().saturating_sub(trimmed.len()) as f64 / (sr as f64);
            let eff_gate = (s.gate_sec as f64 - trim_sec).max(0.05);
            let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
            let ref_feat = compute_audio_features(trimmed, sr, s.midi_pitch, Some(eff_gate), peak);
            let ref_packed = pack_features(&ref_feat, s.midi_pitch);

            let (g0, f0, det0, vol0) = decode_target(&s.t0);
            let f0_opt = if f0.filt_enabled != 0 { Some(&f0) } else { None };
            let sample = NoteSample {
                midi_pitch: s.midi_pitch,
                gate_sec: eff_gate as f32,
                velocity_dyn: 1.0,
            };
            let (l1_wav, l1_ep) =
                render_cross_sid_mix(&[(&g0, f0_opt, det0, vol0)], &sample, &renderer, false);
            let l1_feat = compute_audio_features(&l1_wav, sr, s.midi_pitch, Some(eff_gate), l1_ep);
            let l1_packed = pack_features(&l1_feat, s.midi_pitch);

            Ok((build_l2_input(&ref_packed, &l1_packed), s.t1, s.weight))
        })
        .collect();
    let rows = rows?;

    let out_file =
        File::create(out_dataset_bin).map_err(|e| format!("create {}: {}", out_dataset_bin, e))?;
    let mut writer = BufWriter::with_capacity(1 << 20, out_file);
    write_u32_le(&mut writer, MAGIC)?;
    write_u32_le(&mut writer, rows.len() as u32)?;
    write_u32_le(&mut writer, N_L2_FEAT as u32)?;
    write_u32_le(&mut writer, (N_TGT + 1) as u32)?;

    for (feat, t1, w) in &rows {
        for &v in feat {
            write_f32_le(&mut writer, v)?;
        }
        for &v in t1 {
            write_f32_le(&mut writer, v)?;
        }
        write_f32_le(&mut writer, *w)?;
    }

    writer
        .flush()
        .map_err(|e| format!("flush {}: {}", out_dataset_bin, e))?;
    eprintln!(
        "[dump-layer2-specs] Wrote {} Layer-2 residual rows to {} in {:.2}s",
        rows.len(),
        out_dataset_bin,
        t_start.elapsed().as_secs_f64()
    );
    Ok(())
}

fn find_best_1v_pred(
    cands: &[[f32; N_TGT]],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    renderer: &FastGt2SidRenderer,
) -> (f32, SidGenome, f32, SidGenome, Option<FilterSpec>) {
    let mut dry_loss = f32::INFINITY;
    let mut any_loss = f32::INFINITY;
    let mut dry_g = SidGenome::default();
    let mut best_g = SidGenome::default();
    let mut best_f_opt: Option<FilterSpec> = None;

    for tgt in cands {
        let (g, f, _, _) = decode_target(tgt);
        let d_loss =
            eval_single_genome_ex(&g, samples, ref_feats, None, 1, 0.0, renderer, false);
        if d_loss < dry_loss {
            dry_loss = d_loss;
            dry_g = g;
        }
        if d_loss < any_loss {
            any_loss = d_loss;
            best_g = g;
            best_f_opt = None;
        }
        if f.filt_enabled != 0 {
            let f_loss = eval_single_genome_ex(
                &g,
                samples,
                ref_feats,
                Some(&f),
                1,
                0.0,
                renderer,
                false,
            );
            if f_loss < any_loss {
                any_loss = f_loss;
                best_g = g;
                best_f_opt = Some(f);
            }
        }
    }

    (dry_loss, dry_g, any_loss, best_g, best_f_opt)
}

fn cmd_dump_sf2_l2_probes(
    sf2_path: &str,
    v1_pred_bin: &str,
    out_l2_probes_bin: &str,
) -> Result<(), String> {
    let (_, preds) = load_preds_bin(v1_pred_bin)?;
    let _ = load_soundfont_cached(sf2_path)?;
    let sr: u32 = 24_000;
    let renderer = FastGt2SidRenderer::new(sr, false, 1);

    let out_file = File::create(out_l2_probes_bin)
        .map_err(|e| format!("create {}: {}", out_l2_probes_bin, e))?;
    let mut writer = BufWriter::new(out_file);
    write_u32_le(&mut writer, MAGIC)?;
    write_u32_le(&mut writer, GM_PROGS.len() as u32)?;
    write_u32_le(&mut writer, N_L2_FEAT as u32)?;
    write_u32_le(&mut writer, 0)?;

    for (i, &prog) in GM_PROGS.iter().enumerate() {
        let (ref_feat, eff_gate) = render_sf2_prog_features(sf2_path, prog)?;
        let ref_packed = pack_features(&ref_feat, 60);
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: eff_gate as f32,
            velocity_dyn: 1.0,
        };
        let samples = [sample];
        let ref_feats = [ref_feat];

        let (_, _, _, best_g, best_f_opt) =
            find_best_1v_pred(&preds[i], &samples, &ref_feats, &renderer);
        let (l1_wav, l1_ep) = render_cross_sid_mix(
            &[(&best_g, best_f_opt.as_ref(), 0.0, 15)],
            &sample,
            &renderer,
            false,
        );
        let l1_feat = compute_audio_features(&l1_wav, sr, 60, Some(eff_gate), l1_ep);
        let l1_packed = pack_features(&l1_feat, 60);
        let l2_in = build_l2_input(&ref_packed, &l1_packed);
        for &v in &l2_in {
            write_f32_le(&mut writer, v)?;
        }
    }

    writer
        .flush()
        .map_err(|e| format!("flush {}: {}", out_l2_probes_bin, e))?;
    println!(
        "Wrote {} Layer-2 probe vectors to {}",
        GM_PROGS.len(),
        out_l2_probes_bin
    );
    Ok(())
}

fn eval_cross_sid_layers_ms_ex(
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    renderer: &FastGt2SidRenderer,
) -> f32 {
    if layers.is_empty() || samples.is_empty() || ref_feats.len() != samples.len() {
        return f32::INFINITY;
    }
    let mut cand_feats = Vec::with_capacity(samples.len());
    let mut dyns = Vec::with_capacity(samples.len());
    for s in samples {
        let (mix, ep_max) = render_cross_sid_mix(layers, s, renderer, false);
        cand_feats.push(compute_audio_features(
            &mix,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
        ));
        dyns.push(s.velocity_dyn);
    }
    compute_patch_loss(ref_feats, &cand_feats, layers[0].0, &dyns, 0.0)
}

#[allow(clippy::too_many_arguments)]
fn refine_l2_mix_sa50(
    l1_g: &SidGenome,
    l1_f_opt: Option<&FilterSpec>,
    init_g: SidGenome,
    init_f_opt: Option<FilterSpec>,
    init_detune: f32,
    init_vol: u8,
    init_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    renderer: &FastGt2SidRenderer,
    seed: u64,
) -> f32 {
    if !init_loss.is_finite() {
        return init_loss;
    }
    let mut rng = SmallRng::seed_from_u64(seed);
    let mut cur_g = init_g;
    let mut cur_f_opt = init_f_opt;
    let mut cur_det = init_detune.clamp(-25.0, 25.0);
    let mut cur_vol = init_vol.clamp(1, 15);
    let mut cur_loss = init_loss;
    let mut best_loss = init_loss;

    const ITERS: usize = 50;
    for step in 0..ITERS {
        let frac = 1.0 - (step as f32 / ITERS as f32);
        let temp = (0.04 * frac * frac).max(0.001);

        let mut cand_g = cur_g;
        let mut cand_f_opt = cur_f_opt;
        let mut cand_det = cur_det;
        let mut cand_vol = cur_vol;

        let n_params = if cand_f_opt.is_some() { 5usize } else { 3usize };
        let n_mut = if rng.random_bool(0.35) { 2usize } else { 1usize };
        for _ in 0..n_mut {
            match rng.random_range(0..n_params) {
                0 => {
                    let dv = rng.random_range(-3i32..=3);
                    let next_v = (cand_vol as i32 + dv).clamp(1, 15) as u8;
                    cand_vol = if next_v == cand_vol {
                        if cand_vol < 15 { cand_vol + 1 } else { cand_vol - 1 }
                    } else {
                        next_v
                    };
                }
                1 => {
                    cand_det = (cand_det + rng.random_range(-8.0f32..=8.0f32)).clamp(-25.0, 25.0);
                }
                2 => {
                    let mut sus = ((cand_g.sr >> 4) & 0x0F) as i32;
                    let mut rel = (cand_g.sr & 0x0F) as i32;
                    if rng.random_bool(0.5) {
                        sus = (sus + rng.random_range(-3i32..=3)).clamp(0, 15);
                    } else {
                        rel = (rel + rng.random_range(-3i32..=3)).clamp(0, 15);
                    }
                    cand_g.sr = ((sus as u8) << 4) | (rel as u8);
                }
                3 => {
                    if let Some(ref mut f) = cand_f_opt {
                        let dc = rng.random_range(-32i32..=32);
                        let new_cut = (f.filt_cutoff as i32 + dc).clamp(4, 255) as u8;
                        f.filt_cutoff = new_cut;
                        f.filt_env_start = new_cut;
                    }
                }
                _ => {
                    if let Some(ref mut f) = cand_f_opt {
                        let dr = rng.random_range(-3i32..=3);
                        f.filt_res = (f.filt_res as i32 + dr).clamp(0, 15) as u8;
                    }
                }
            }
        }

        let cand_loss = eval_cross_sid_layers_ms_ex(
            &[(l1_g, l1_f_opt, 0.0, 15), (&cand_g, cand_f_opt.as_ref(), cand_det, cand_vol)],
            samples,
            ref_feats,
            renderer,
        );

        let accept = cand_loss <= cur_loss
            || rng.random_range(0.0f32..1.0f32) < ((cur_loss - cand_loss) / temp).exp();
        if accept {
            cur_g = cand_g;
            cur_f_opt = cand_f_opt;
            cur_det = cand_det;
            cur_vol = cand_vol;
            cur_loss = cand_loss;
            if cand_loss < best_loss {
                best_loss = cand_loss;
            }
        }
    }

    best_loss
}

fn mean(xs: &[f32]) -> f32 {
    if xs.is_empty() {
        return 0.0;
    }
    xs.iter().sum::<f32>() / (xs.len() as f32)
}

fn median(xs: &[f32]) -> f32 {
    if xs.is_empty() {
        return 0.0;
    }
    let mut v = xs.to_vec();
    v.sort_by(f32::total_cmp);
    let mid = v.len() / 2;
    if v.len() % 2 == 1 {
        v[mid]
    } else {
        0.5 * (v[mid - 1] + v[mid])
    }
}

fn cmd_eval(sf2_path: &str, pred_bin: &str, l2_pred_bin: Option<&str>) -> Result<(), String> {
    let (_k, preds) = load_preds_bin(pred_bin)?;
    let l2_preds_opt = match l2_pred_bin {
        Some(p) => Some(load_preds_bin(p)?),
        None => None,
    };

    let n_inst = GM_PROGS.len();
    let renderer = FastGt2SidRenderer::new(24_000, false, 1);
    let opts = SearchOptions {
        restarts: 2,
        ..Default::default()
    };
    let opts_half = SearchOptions {
        restarts: 1,
        ..opts
    };

    let mut base0_all = Vec::with_capacity(n_inst);
    let mut nn0_dry_all = Vec::with_capacity(n_inst);
    let mut nn0_any_all = Vec::with_capacity(n_inst);
    let mut base_sa_all = Vec::with_capacity(n_inst);
    let mut nn_sa_dry_all = Vec::with_capacity(n_inst);
    let mut nn_sa_any_all = Vec::with_capacity(n_inst);
    let mut best1v_all = Vec::with_capacity(n_inst);
    let mut nn_2v_all = Vec::with_capacity(n_inst);
    let mut nn_2v_sa50_all = Vec::with_capacity(n_inst);

    if l2_preds_opt.is_some() {
        println!(
            "{:>4} | {:>9} | {:>9} | {:>9} | {:>9} | {:>11} | {:>11} | {:>9} | {:>9} | {:>10}",
            "Prog",
            "Base@0",
            "NN_Dry@0",
            "NN_Any@0",
            "BaseSA300",
            "NNSA150_Dry",
            "NNSA150_Any",
            "1V_Best",
            "NN_2V@0",
            "NN_2V_SA50"
        );
        println!("{}", "-".repeat(117));
    } else {
        println!(
            "{:>4} | {:>9} | {:>9} | {:>9} | {:>9} | {:>11} | {:>11}",
            "Prog", "Base@0", "NN_Dry@0", "NN_Any@0", "BaseSA300", "NNSA150_Dry", "NNSA150_Any"
        );
        println!("{}", "-".repeat(80));
    }

    for (i, &prog) in GM_PROGS.iter().enumerate() {
        let (ref_feat, eff_gate) = render_sf2_prog_features(sf2_path, prog)?;
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: eff_gate as f32,
            velocity_dyn: 1.0,
        };
        let samples = [sample];
        let ref_feats = [ref_feat];

        // Baseline 0-iter
        let seed0 = SidGenome {
            ad: 0x09,
            sr: 0xA0,
            gatetimer: 2,
            firstwave: 0xFF,
            wt_len: 1,
            wt_wave: {
                let mut w = [0u8; 16];
                w[0] = 0x41;
                w
            },
            pt_init: 0x0800,
            ..Default::default()
        };

        let mut base_cands = generate_analytical_seeds(&seed0, &ref_feats, 1);
        base_cands.extend(generate_coarse_sweep_candidates_ex(&seed0, 1, &opts));

        let mut base_0_loss = f32::INFINITY;
        let mut base_0_g = seed0;
        for g in base_cands {
            let loss =
                eval_single_genome_ex(&g, &samples, &ref_feats, None, 1, 0.0, &renderer, false);
            if loss < base_0_loss {
                base_0_loss = loss;
                base_0_g = g;
            }
        }

        // Neural 0-iter
        let (nn_0_dry_loss, nn_0_dry_g, nn_0_any_loss, nn_0_best_g, nn_0_best_f_opt) =
            find_best_1v_pred(&preds[i], &samples, &ref_feats, &renderer);

        // SA Convergence
        let (_, base_sa_loss, _) = optimize_instrument_sa_ex(
            &samples,
            &ref_feats,
            &base_0_g,
            None,
            300,
            1364 + i as u64,
            1,
            1,
            0.0,
            &renderer,
            &opts,
        );
        let (_, nn_sa_dry_loss, _) = optimize_instrument_sa_ex(
            &samples,
            &ref_feats,
            &nn_0_dry_g,
            None,
            150,
            7777 + i as u64,
            1,
            1,
            0.0,
            &renderer,
            &opts_half,
        );
        let (_, nn_sa_any_loss, _) = optimize_instrument_sa_ex(
            &samples,
            &ref_feats,
            &nn_0_best_g,
            nn_0_best_f_opt.as_ref(),
            150,
            9999 + i as u64,
            1,
            1,
            0.0,
            &renderer,
            &opts_half,
        );

        if let Some((_, ref l2_preds)) = l2_preds_opt {
            let (l1_g, l1_f_opt, best_1v_loss) = if nn_0_any_loss <= base_0_loss {
                (&nn_0_best_g, nn_0_best_f_opt.as_ref(), nn_0_any_loss)
            } else {
                (&base_0_g, None, base_0_loss)
            };

            let mut best_2v_loss = f32::INFINITY;
            let mut best_2v_g = SidGenome::default();
            let mut best_2v_f_opt: Option<FilterSpec> = None;
            let mut best_2v_det = 0.0f32;
            let mut best_2v_vol = 15u8;

            for tgt2 in &l2_preds[i] {
                let (g2, f2, det2, vol2) = decode_target(tgt2);
                let l_dry = eval_cross_sid_layers_ms_ex(
                    &[(l1_g, l1_f_opt, 0.0, 15), (&g2, None, det2, vol2)],
                    &samples,
                    &ref_feats,
                    &renderer,
                );
                if l_dry < best_2v_loss {
                    best_2v_loss = l_dry;
                    best_2v_g = g2;
                    best_2v_f_opt = None;
                    best_2v_det = det2;
                    best_2v_vol = vol2;
                }
                if f2.filt_enabled != 0 {
                    let l_filt = eval_cross_sid_layers_ms_ex(
                        &[(l1_g, l1_f_opt, 0.0, 15), (&g2, Some(&f2), det2, vol2)],
                        &samples,
                        &ref_feats,
                        &renderer,
                    );
                    if l_filt < best_2v_loss {
                        best_2v_loss = l_filt;
                        best_2v_g = g2;
                        best_2v_f_opt = Some(f2);
                        best_2v_det = det2;
                        best_2v_vol = vol2;
                    }
                }
            }

            let best_2v_sa50_loss = refine_l2_mix_sa50(
                l1_g,
                l1_f_opt,
                best_2v_g,
                best_2v_f_opt,
                best_2v_det,
                best_2v_vol,
                best_2v_loss,
                &samples,
                &ref_feats,
                &renderer,
                0x2A50_0000_u64 + i as u64,
            );

            println!(
                "{:>4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>11.4} | {:>11.4} | {:>9.4} | {:>9.4} | {:>10.4}",
                prog,
                base_0_loss,
                nn_0_dry_loss,
                nn_0_any_loss,
                base_sa_loss,
                nn_sa_dry_loss,
                nn_sa_any_loss,
                best_1v_loss,
                best_2v_loss,
                best_2v_sa50_loss
            );
            best1v_all.push(best_1v_loss);
            nn_2v_all.push(best_2v_loss);
            nn_2v_sa50_all.push(best_2v_sa50_loss);
        } else {
            println!(
                "{:>4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>11.4} | {:>11.4}",
                prog,
                base_0_loss,
                nn_0_dry_loss,
                nn_0_any_loss,
                base_sa_loss,
                nn_sa_dry_loss,
                nn_sa_any_loss
            );
        }

        base0_all.push(base_0_loss);
        nn0_dry_all.push(nn_0_dry_loss);
        nn0_any_all.push(nn_0_any_loss);
        base_sa_all.push(base_sa_loss);
        nn_sa_dry_all.push(nn_sa_dry_loss);
        nn_sa_any_all.push(nn_sa_any_loss);
    }

    if l2_preds_opt.is_some() {
        println!("{}", "-".repeat(117));
        println!(
            "{:>4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>11.4} | {:>11.4} | {:>9.4} | {:>9.4} | {:>10.4}",
            "Mean",
            mean(&base0_all),
            mean(&nn0_dry_all),
            mean(&nn0_any_all),
            mean(&base_sa_all),
            mean(&nn_sa_dry_all),
            mean(&nn_sa_any_all),
            mean(&best1v_all),
            mean(&nn_2v_all),
            mean(&nn_2v_sa50_all)
        );
        println!(
            "{:>4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>11.4} | {:>11.4} | {:>9.4} | {:>9.4} | {:>10.4}",
            "Med",
            median(&base0_all),
            median(&nn0_dry_all),
            median(&nn0_any_all),
            median(&base_sa_all),
            median(&nn_sa_dry_all),
            median(&nn_sa_any_all),
            median(&best1v_all),
            median(&nn_2v_all),
            median(&nn_2v_sa50_all)
        );
    } else {
        println!("{}", "-".repeat(80));
        println!(
            "{:>4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>11.4} | {:>11.4}",
            "Mean",
            mean(&base0_all),
            mean(&nn0_dry_all),
            mean(&nn0_any_all),
            mean(&base_sa_all),
            mean(&nn_sa_dry_all),
            mean(&nn_sa_any_all)
        );
        println!(
            "{:>4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>9.4} | {:>11.4} | {:>11.4}",
            "Med",
            median(&base0_all),
            median(&nn0_dry_all),
            median(&nn0_any_all),
            median(&base_sa_all),
            median(&nn_sa_dry_all),
            median(&nn_sa_any_all)
        );
    }

    let win_nn0_dry = nn0_dry_all
        .iter()
        .zip(base0_all.iter())
        .filter(|(a, b)| a < b)
        .count();
    let win_nn0_any = nn0_any_all
        .iter()
        .zip(base0_all.iter())
        .filter(|(a, b)| a < b)
        .count();
    let win_nnsa_dry = nn_sa_dry_all
        .iter()
        .zip(base_sa_all.iter())
        .filter(|(a, b)| a < b)
        .count();
    let win_nnsa_any = nn_sa_any_all
        .iter()
        .zip(base_sa_all.iter())
        .filter(|(a, b)| a < b)
        .count();

    println!(
        "Win-rates: NN_Dry@0 < Base@0: {}/{} ({:.1}%) | NN_Any@0 < Base@0: {}/{} ({:.1}%) | NNSA150_Dry < BaseSA300: {}/{} ({:.1}%) | NNSA150_Any < BaseSA300: {}/{} ({:.1}%)",
        win_nn0_dry,
        n_inst,
        100.0 * win_nn0_dry as f32 / n_inst as f32,
        win_nn0_any,
        n_inst,
        100.0 * win_nn0_any as f32 / n_inst as f32,
        win_nnsa_dry,
        n_inst,
        100.0 * win_nnsa_dry as f32 / n_inst as f32,
        win_nnsa_any,
        n_inst,
        100.0 * win_nnsa_any as f32 / n_inst as f32
    );

    if l2_preds_opt.is_some() {
        let win_2v = nn_2v_all
            .iter()
            .zip(best1v_all.iter())
            .filter(|(a, b)| a < b)
            .count();
        let win_2v_sa50 = nn_2v_sa50_all
            .iter()
            .zip(best1v_all.iter())
            .filter(|(a, b)| a < b)
            .count();
        println!(
            "2V win-rate: NN_2V@0 < 1V_Best: {}/{} ({:.1}%) | 2V_SA50 win-rate: NN_2V_SA50 < 1V_Best: {}/{} ({:.1}%)",
            win_2v,
            n_inst,
            100.0 * win_2v as f32 / n_inst as f32,
            win_2v_sa50,
            n_inst,
            100.0 * win_2v_sa50 as f32 / n_inst as f32
        );
    }

    Ok(())
}

fn print_usage() {
    eprintln!("Usage:");
    eprintln!("  ml_seed_proto gen <out_bin> <count> [hvsc_priors_bin]");
    eprintln!("  ml_seed_proto gen-layer2 <out_bin> <count> [hvsc_priors_bin]");
    eprintln!("  ml_seed_proto dump-sf2 <sf2_path> <out_bin>");
    eprintln!("  ml_seed_proto dump-sf2-specs <ms_sf2> <fr_sf2> <specs_bin> <out_dataset_bin>");
    eprintln!("  ml_seed_proto dump-layer2-specs <ms_sf2> <specs_bin> <out_dataset_bin>");
    eprintln!("  ml_seed_proto dump-sf2-l2-probes <sf2_path> <v1_pred_bin> <out_l2_probes_bin>");
    eprintln!("  ml_seed_proto eval <sf2_path> <pred_bin> [l2_pred_bin]");
}

fn main() {
    let args: Vec<String> = env::args().collect();
    if args.len() < 2 {
        print_usage();
        std::process::exit(1);
    }

    let res = match args[1].as_str() {
        "gen" => {
            if args.len() != 4 && args.len() != 5 {
                print_usage();
                std::process::exit(1);
            }
            let count: usize = args[3].parse().unwrap_or_else(|e| {
                eprintln!("Invalid count '{}': {}", args[3], e);
                std::process::exit(1);
            });
            let priors = args.get(4).map(String::as_str);
            cmd_gen(&args[2], count, priors)
        }
        "gen-layer2" => {
            if args.len() != 4 && args.len() != 5 {
                print_usage();
                std::process::exit(1);
            }
            let count: usize = args[3].parse().unwrap_or_else(|e| {
                eprintln!("Invalid count '{}': {}", args[3], e);
                std::process::exit(1);
            });
            let priors = args.get(4).map(String::as_str);
            cmd_gen_layer2(&args[2], count, priors)
        }
        "dump-sf2" => {
            if args.len() != 4 {
                print_usage();
                std::process::exit(1);
            }
            cmd_dump_sf2(&args[2], &args[3])
        }
        "dump-sf2-specs" => {
            if args.len() != 6 {
                print_usage();
                std::process::exit(1);
            }
            cmd_dump_sf2_specs(&args[2], &args[3], &args[4], &args[5])
        }
        "dump-layer2-specs" => {
            if args.len() != 5 {
                print_usage();
                std::process::exit(1);
            }
            cmd_dump_layer2_specs(&args[2], &args[3], &args[4])
        }
        "dump-sf2-l2-probes" => {
            if args.len() != 5 {
                print_usage();
                std::process::exit(1);
            }
            cmd_dump_sf2_l2_probes(&args[2], &args[3], &args[4])
        }
        "eval" => {
            if args.len() != 4 && args.len() != 5 {
                print_usage();
                std::process::exit(1);
            }
            let l2_pred = args.get(4).map(String::as_str);
            cmd_eval(&args[2], &args[3], l2_pred)
        }
        other => {
            eprintln!("Unknown subcommand: {}", other);
            print_usage();
            std::process::exit(1);
        }
    };

    if let Err(err) = res {
        eprintln!("Error: {}", err);
        std::process::exit(1);
    }
}
