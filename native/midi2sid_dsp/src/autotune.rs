use crate::loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use crate::sid_model::{
    compute_physical_gatetimers, enforce_nohr_noise_invariant, genome_uses_pulse,
    is_nohr_lfsr_safe, sanitize_pulsetable, FastGt2SidRenderer, FilterSpec, SidGenome, PAL_FPS,
    SID_RATE_PERIODS,
};
use rand::rngs::SmallRng;
use rand::{Rng, SeedableRng};
use rayon::prelude::*;
use std::collections::{HashMap, HashSet};

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NoteSample {
    pub midi_pitch: i32,
    pub gate_sec: f32,
    pub velocity_dyn: f32,
}

#[derive(Hash, Eq, PartialEq, Clone)]
struct GenomeCacheKey {
    ad: u8,
    sr: u8,
    gatetimer: u8,
    firstwave: u8,
    wt_len: u8,
    wt_loop: i8,
    wt_wave: [u8; 16],
    wt_note: [u8; 16],
    pt_key: Option<(u16, u8, i8, u8, u8)>,
    vib_key: (u8, u8, u8),
}

fn genome_cache_key(g: &SidGenome, voices_mode: i32, multispeed: i32) -> GenomeCacheKey {
    let ms_scale = if multispeed == 0 {
        0.5
    } else {
        multispeed.max(1) as f64
    };
    let uses_p = genome_uses_pulse(g) || voices_mode >= 2;
    let pt_key = if uses_p {
        let _ = ms_scale;
        Some((
            g.pt_init & 0x0FFF,
            g.pt_att_ticks,
            g.pt_att_delta,
            g.pt_lfo_ticks,
            g.pt_lfo_speed,
        ))
    } else {
        None
    };
    let vib_key = if g.vibdelay > 0 || g.has_vib != 0 {
        (g.vibdelay, g.vib_cmp & 0xFE, g.vib_shift)
    } else {
        (0, 0, 0)
    };
    let mut wt_wave = [0u8; 16];
    let mut wt_note = [0u8; 16];
    let n = (g.wt_len as usize).min(16);
    wt_wave[..n].copy_from_slice(&g.wt_wave[..n]);
    wt_note[..n].copy_from_slice(&g.wt_note[..n]);
    GenomeCacheKey {
        ad: g.ad,
        sr: g.sr,
        gatetimer: g.gatetimer,
        firstwave: g.firstwave,
        wt_len: n as u8,
        wt_loop: g.wt_loop,
        wt_wave,
        wt_note,
        pt_key,
        vib_key,
    }
}

fn set_wt_rows(g: &mut SidGenome, rows: &[(u8, u8)]) {
    let n = rows.len().min(16);
    g.wt_len = n as u8;
    g.wt_loop = -1;
    g.wt_wave = [0; 16];
    g.wt_note = [0; 16];
    for (i, &(w, note)) in rows[..n].iter().enumerate() {
        g.wt_wave[i] = w;
        g.wt_note[i] = note;
    }
}

fn simplify_wavetable(g: &mut SidGenome) {
    if g.wt_loop >= 0 {
        return;
    }
    while g.wt_len > 1 {
        let len = g.wt_len as usize;
        let w_last = g.wt_wave[len - 1];
        let n_last = g.wt_note[len - 1];
        let w_prev = g.wt_wave[len - 2];
        let n_prev = g.wt_note[len - 2];
        if (w_last >= 0x10 && w_last == w_prev && (n_last == n_prev || n_last == 0x80))
            || (w_last <= 0x0F && n_last == 0x80)
        {
            g.wt_wave[len - 1] = 0;
            g.wt_note[len - 1] = 0;
            g.wt_len -= 1;
        } else {
            break;
        }
    }
}

pub fn generate_coarse_sweep_candidates(seed_genome: &SidGenome, multispeed: i32) -> Vec<SidGenome> {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut candidates = vec![*seed_genome];

    let seed_off0 = if seed_genome.wt_len > 0 && seed_genome.wt_note[0] < 0x80 {
        seed_genome.wt_note[0]
    } else {
        0x00
    };

    let d3 = ((3.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
    let d6 = ((6.0 * ms_scale).round() as i32).clamp(1, 15) as u8;

    let mut wt_archetypes: Vec<Vec<(u8, u8)>> = vec![
        vec![(0x21, 0x00)],
        vec![(0x41, 0x00)],
        vec![(0x11, 0x00)],
        vec![(0x51, 0x00)],
        vec![(0x41, seed_off0), (0x21, 0x00)],
        vec![(0x51, seed_off0), (0x21, 0x00)],
        vec![(0x11, 0x00), (d4, 0x80), (0x51, 0x00), (d6, 0x80), (0x21, 0x00)],
        vec![(0x11, 0x00), (d3, 0x80), (0x41, 0x00), (d5, 0x80), (0x61, 0x00)],
        vec![(0x11, 0x00), (d4, 0x80), (0x21, 0x00)],
    ];
    if seed_genome.wt_len > 0 && seed_genome.wt_wave[0] == 0x81 {
        wt_archetypes.push(vec![(0x81, 0x9C)]);
        wt_archetypes.push(vec![(0x81, 0xAE)]);
        wt_archetypes.push(vec![(0x81, 0xC0)]);
        wt_archetypes.push(vec![(0x81, 0xD0)]);
    }
    if ms >= 2 {
        wt_archetypes.push(vec![(0x81, 0xD6), (0x21, 0x00)]);
        wt_archetypes.push(vec![(0x81, 0xD4), (0x11, 0x00), (d4, 0x80), (0x21, 0x00)]);
    }
    if ms >= 4 {
        wt_archetypes.push(vec![(0x81, 0xDA), (0x41, 0x00)]);
        wt_archetypes.push(vec![(0x81, 0xD8), (0x11, 0x00), (d3, 0x80), (0x21, 0x00)]);
    }

    let pw_archetypes: [(u16, u8, i8, u8, u8); 5] = [
        (0x0740, 0, 0, ((32.0 * ms_scale).round() as i32).clamp(2, 127) as u8, ((6.0 / ms_scale).round() as i32).max(1) as u8),
        (
            0x0580,
            ((8.0 * ms_scale).round() as i32).clamp(1, 127) as u8,
            ((16.0 / ms_scale).round() as i32).max(1) as i8,
            ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8,
            ((10.0 / ms_scale).round() as i32).max(1) as u8,
        ),
        (
            0x0380,
            ((6.0 * ms_scale).round() as i32).clamp(1, 127) as u8,
            ((20.0 / ms_scale).round() as i32).max(1) as i8,
            ((24.0 * ms_scale).round() as i32).clamp(2, 127) as u8,
            ((14.0 / ms_scale).round() as i32).max(1) as u8,
        ),
        (0x0240, 0, 0, ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8, ((10.0 / ms_scale).round() as i32).max(1) as u8),
        (0x0400, 0, 0, 0, 0),
    ];

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let env_archetypes: [(u8, u8, u8, u8); 9] = [
        (seed_genome.ad, seed_genome.sr, seed_genome.gatetimer, seed_genome.firstwave),
        (0x06, 0x28, gt_hr, 0x09),
        (0x08, 0x29, gt_hr, 0xFF),
        (0x09, 0x5A, gt_hr, 0x09),
        (0x14, 0xB8, gt_hr, 0xFF),
        (0x28, 0xD8, gt_hr, 0xFF),
        (0x48, 0xE8, gt_nohr, 0xFF),
        (0x78, 0xF8, gt_nohr, 0xFF),
        (0x98, 0xF8, gt_nohr, 0xFF),
    ];

    for wt_seq in &wt_archetypes {
        let uses_p_seq = wt_seq.iter().any(|&(w, _)| (0x40..0xE0).contains(&w) && (w & 0x40) != 0);
        let (pw_i, att_t, att_d, lfo_t, lfo_s) = if uses_p_seq {
            pw_archetypes[1]
        } else {
            pw_archetypes[0]
        };
        let is_morph = wt_seq.len() >= 3;
        let envs_for_wt: &[usize] = if is_morph {
            &[0, 4, 5, 6]
        } else {
            &[0, 1, 2, 3, 4, 5, 6, 7, 8]
        };
        for &ei in envs_for_wt {
            let (ad_val, sr_val, gt_val, fw_val) = env_archetypes[ei];
            let mut cand = *seed_genome;
            cand.ad = ad_val;
            cand.sr = sr_val;
            cand.gatetimer = gt_val;
            cand.firstwave = fw_val;
            set_wt_rows(&mut cand, wt_seq);
            cand.pt_init = pw_i;
            cand.pt_att_ticks = att_t;
            cand.pt_att_delta = att_d;
            cand.pt_lfo_ticks = lfo_t;
            cand.pt_lfo_speed = lfo_s;
            sanitize_pulsetable(&mut cand);
            enforce_nohr_noise_invariant(&mut cand, ms);
            simplify_wavetable(&mut cand);
            candidates.push(cand);
        }
    }

    let extra_wts: [&[(u8, u8)]; 2] = [&[(0x41, 0x00)], &[(0x51, 0x00), (0x41, 0x00)]];
    for pw_spec in &pw_archetypes[2..] {
        for wt_seq in &extra_wts {
            for &ei in &[1usize, 4usize] {
                let (ad_val, sr_val, gt_val, fw_val) = env_archetypes[ei];
                let mut cand = *seed_genome;
                cand.ad = ad_val;
                cand.sr = sr_val;
                cand.gatetimer = gt_val;
                cand.firstwave = fw_val;
                set_wt_rows(&mut cand, wt_seq);
                cand.pt_init = pw_spec.0;
                cand.pt_att_ticks = pw_spec.1;
                cand.pt_att_delta = pw_spec.2;
                cand.pt_lfo_ticks = pw_spec.3;
                cand.pt_lfo_speed = pw_spec.4;
                sanitize_pulsetable(&mut cand);
                candidates.push(cand);
            }
        }
    }

    let mut seen = HashSet::new();
    let mut unique = Vec::with_capacity(candidates.len());
    for c in candidates {
        let k = genome_cache_key(&c, 1, ms);
        if seen.insert(k) {
            unique.push(c);
        }
    }
    unique
}

pub fn mutate_genome(
    base_genome: &SidGenome,
    rng: &mut SmallRng,
    temperature: f64,
    multispeed: i32,
) -> SidGenome {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut g = *base_genome;
    let can_long_fx = if g.max_gate_sec > 0.0 {
        g.max_gate_sec >= 0.35
    } else if g.dur_rows >= 0 {
        g.dur_rows >= 6
    } else {
        true
    };
    let can_vib = can_long_fx;

    let mut allowed = [0u8; 4];
    let mut n_allowed = 2usize;
    allowed[0] = 0;
    allowed[1] = 1;
    if genome_uses_pulse(&g) {
        allowed[n_allowed] = 2;
        n_allowed += 1;
    }
    if can_vib {
        allowed[n_allowed] = 3;
        n_allowed += 1;
    }
    let choice = allowed[rng.gen_range(0..n_allowed)];
    let step_scale: i32 = if temperature >= 0.55 { 3 } else { 1 };

    if choice == 0 {
        let mut a = ((g.ad >> 4) & 0x0F) as i32;
        let mut d = (g.ad & 0x0F) as i32;
        let mut s = ((g.sr >> 4) & 0x0F) as i32;
        let mut r = (g.sr & 0x0F) as i32;
        let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
        let onset_modes = [(gt_hr, 0x09u8), (gt_hr, 0xFFu8), (gt_nohr, 0xFFu8)];
        let cur_onset = (g.gatetimer, g.firstwave);
        if temperature < 0.35 {
            let which = rng.gen_range(0..5);
            let delta = if rng.gen_bool(0.5) { 1 } else { -1 };
            match which {
                0 => a = (a + delta).clamp(0, 11),
                1 => d = (d + delta).clamp(0, 15),
                2 => s = (s + delta).clamp(0, 15),
                3 => r = (r + delta).clamp(0, 15),
                _ => {
                    let alt: Vec<(u8, u8)> = onset_modes.iter().copied().filter(|&m| m != cur_onset).collect();
                    let pick = if alt.is_empty() {
                        onset_modes[rng.gen_range(0..onset_modes.len())]
                    } else {
                        alt[rng.gen_range(0..alt.len())]
                    };
                    g.gatetimer = pick.0;
                    g.firstwave = pick.1;
                }
            }
        } else {
            a = (a + rng.gen_range(-step_scale..=step_scale)).clamp(0, 11);
            d = (d + rng.gen_range(-2..=2)).clamp(0, 15);
            s = (s + rng.gen_range(-2..=2)).clamp(0, 15);
            r = (r + rng.gen_range(-2..=2)).clamp(0, 15);
            if rng.gen::<f64>() < 0.25 {
                let alt: Vec<(u8, u8)> = onset_modes.iter().copied().filter(|&m| m != cur_onset).collect();
                let pick = if alt.is_empty() {
                    onset_modes[rng.gen_range(0..onset_modes.len())]
                } else {
                    alt[rng.gen_range(0..alt.len())]
                };
                g.gatetimer = pick.0;
                g.firstwave = pick.1;
            }
        }
        g.ad = ((a as u8) << 4) | (d as u8);
        g.sr = ((s as u8) << 4) | (r as u8);
        enforce_nohr_noise_invariant(&mut g, ms);
    } else if choice == 1 {
        let wt_len = (g.wt_len as usize).min(16);
        let mut wt: Vec<(u8, u8)> = (0..wt_len).map(|i| (g.wt_wave[i], g.wt_note[i])).collect();
        let sust_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61];
        let sust_w = sust_pool[rng.gen_range(0..sust_pool.len())];
        let wave_rows: Vec<(u8, u8)> = wt.iter().copied().filter(|&(w, _)| w > 0x0F).collect();
        let cur_off0 = if wave_rows.len() >= 2 && wave_rows[0].1 < 0x80 {
            wave_rows[0].1
        } else {
            0x00
        };
        let off0 = if cur_off0 != 0x00 && rng.gen::<f64>() < 0.45 {
            cur_off0
        } else {
            0x00
        };

        let has_noise = wt.iter().any(|&(w, _)| w == 0x81);
        let allow_rosin = has_noise || ms >= 2;
        let delay_idxs: Vec<usize> = wt
            .iter()
            .enumerate()
            .filter_map(|(i, &(w, _))| if (0x01..=0x0F).contains(&w) { Some(i) } else { None })
            .collect();
        let can_morph = can_long_fx;

        let sub_op = rng.gen_range(0..if can_morph { 6 } else { 4 });
        if sub_op == 0 {
            let mut trans_cands = vec![0x41u8, 0x51, 0x21, 0x11];
            if allow_rosin {
                trans_cands.push(0x81);
            }
            let att_w = trans_cands[rng.gen_range(0..trans_cands.len())];
            let att_n = if att_w == 0x81 {
                if has_noise && !wt.is_empty() && wt[0].0 == 0x81 {
                    wt[0].1
                } else {
                    rng.gen_range(0xD0u8..0xE0u8)
                }
            } else {
                off0
            };
            wt = vec![(att_w, att_n), (sust_w, 0x00)];
        } else if sub_op == 1 {
            wt = vec![(sust_w, 0x00)];
        } else if sub_op == 2 {
            let mut trans_cands = vec![0x51u8, 0x41, 0x21, 0x11];
            if allow_rosin {
                trans_cands.push(0x81);
            }
            let att_w = trans_cands[rng.gen_range(0..trans_cands.len())];
            let att_n = if att_w == 0x81 {
                if has_noise && !wt.is_empty() && wt[0].0 == 0x81 {
                    wt[0].1
                } else {
                    rng.gen_range(0xD0u8..0xE0u8)
                }
            } else {
                off0
            };
            let chiff_pool = [0x21u8, 0x41, 0x11, 0x51];
            let chiff_w = chiff_pool[rng.gen_range(0..chiff_pool.len())];
            if can_morph && rng.gen::<f64>() < 0.65 {
                let d_ticks = ((rng.gen_range(2..9) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
                wt = vec![(att_w, att_n), (d_ticks, 0x80), (chiff_w, 0x00), (sust_w, 0x00)];
            } else {
                wt = vec![(att_w, att_n), (chiff_w, 0x00), (sust_w, 0x00)];
            }
        } else if sub_op == 4 && !delay_idxs.is_empty() {
            let d_i = delay_idxs[rng.gen_range(0..delay_idxs.len())];
            let cur_d = (wt[d_i].0 & 0x0F) as i32;
            let raw_step_pool = [-2i32, -1, 1, 2];
            let raw_step = raw_step_pool[rng.gen_range(0..raw_step_pool.len())];
            let mut d_step = (raw_step as f64 * ms_scale).round() as i32;
            if d_step == 0 {
                d_step = if raw_step > 0 { 1 } else { -1 };
            }
            let new_d = (cur_d + d_step).clamp(1, 15) as u8;
            wt[d_i] = (new_d, 0x80);
        } else if sub_op == 5 && can_morph {
            let d1 = ((rng.gen_range(2..7) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let d2 = ((rng.gen_range(3..8) as f64 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let mid_pool = [0x41u8, 0x51, 0x61];
            let mid_w = mid_pool[rng.gen_range(0..mid_pool.len())];
            if rng.gen::<f64>() < 0.50 {
                wt = vec![(0x11, 0x00), (d1, 0x80), (mid_w, 0x00), (d2, 0x80), (sust_w, 0x00)];
            } else {
                wt = vec![(0x11, 0x00), (d1, 0x80), (sust_w, 0x00)];
            }
        } else if wave_rows.len() >= 2 {
            for r_i in (0..wt.len()).rev() {
                if wt[r_i].0 > 0x0F {
                    wt[r_i] = (sust_w, 0x00);
                    break;
                }
            }
            if !wt.is_empty() && wt[0].0 > 0x0F && wt[0].0 != 0x81 {
                wt[0] = (wt[0].0, off0);
            }
        } else {
            wt = vec![(sust_w, 0x00)];
        }

        let max_len = wt.len().min(5);
        set_wt_rows(&mut g, &wt[..max_len]);
        enforce_nohr_noise_invariant(&mut g, ms);
        simplify_wavetable(&mut g);
    } else if choice == 2 {
        let pw_delta = if temperature >= 0.4 {
            rng.gen_range(-256..=256)
        } else {
            rng.gen_range(-80..=80)
        };
        g.pt_init = ((g.pt_init as i32) + pw_delta).clamp(0x0200, 0x08C0) as u16;
        if rng.gen::<f64>() < 0.65 {
            let raw_astep = rng.gen_range(-3..=4);
            let astep = if raw_astep != 0 {
                (raw_astep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let max_att_t = ((16.0 * ms_scale).round() as i32).max(4).min(127);
            g.pt_att_ticks = ((g.pt_att_ticks as i32) + astep).clamp(0, max_att_t) as u8;
            if g.pt_att_ticks > 0 {
                let att_step_lim = ((8.0 / ms_scale).round() as i32).max(1);
                let att_d_cap = ((28.0 / ms_scale).round() as i32).clamp(4, 28);
                let cur_d = if g.pt_att_delta != 0 {
                    g.pt_att_delta as i32
                } else {
                    let pool = [-20.0, -12.0, 12.0, 20.0];
                    let v = pool[rng.gen_range(0..4)];
                    let r = (v / ms_scale).round() as i32;
                    if r == 0 { if v > 0.0 { 1 } else { -1 } } else { r }
                };
                g.pt_att_delta = (cur_d + rng.gen_range(-att_step_lim..=att_step_lim)).clamp(-att_d_cap, att_d_cap) as i8;
            } else {
                g.pt_att_delta = 0;
            }
        }
        if g.pt_lfo_speed == 0 {
            if rng.gen::<f64>() < 0.40 {
                g.pt_lfo_ticks = ((rng.gen_range(16..32) as f64 * ms_scale).round() as i32).clamp(4, 127) as u8;
                g.pt_lfo_speed = ((rng.gen_range(4..16) as f64 / ms_scale).round() as i32).clamp(1, 28) as u8;
            }
        } else if rng.gen::<f64>() < 0.18 {
            g.pt_lfo_ticks = 0;
            g.pt_lfo_speed = 0;
        } else {
            let raw_lstep = rng.gen_range(-6..=6);
            let lstep = if raw_lstep != 0 {
                (raw_lstep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let lfo_step_lim = ((4.0 / ms_scale).round() as i32).max(1);
            let lfo_s_cap = ((28.0 / ms_scale).round() as i32).clamp(4, 28);
            let min_lt = ((4.0 * ms_scale).round() as i32).clamp(2, 64);
            let max_lt = ((44.0 * ms_scale).round() as i32).clamp(8, 127);
            g.pt_lfo_ticks = ((g.pt_lfo_ticks as i32) + lstep).clamp(min_lt, max_lt) as u8;
            g.pt_lfo_speed = ((g.pt_lfo_speed as i32) + rng.gen_range(-lfo_step_lim..=lfo_step_lim)).clamp(0, lfo_s_cap) as u8;
        }
        sanitize_pulsetable(&mut g);
    } else {
        let cur_vd = g.vibdelay as i32;
        let shift_add = (ms_scale.max(1.0).log2().round() as i32).max(0);
        let c1 = (((2.0 * ms_scale).round() as i32) & 0xFE).clamp(2, 0x7E) as u8;
        let c2 = (((4.0 * ms_scale).round() as i32) & 0xFE).clamp(2, 0x7E) as u8;
        let cmp_pool: Vec<u8> = if c1 == c2 { vec![c1] } else { vec![c1.min(c2), c1.max(c2)] };
        let wide_cmp = if cmp_pool.len() > 1 { cmp_pool[1] as i32 } else { -1 };
        let s_narrow = [4 + shift_add, 5 + shift_add, 6 + shift_add];
        let s_wide = [5 + shift_add, 6 + shift_add];

        if cur_vd == 0 {
            g.vibdelay = ((rng.gen_range(10..20) as f64 * ms_scale).round() as i32).clamp(2, 220) as u8;
            let v_cmp = cmp_pool[rng.gen_range(0..cmp_pool.len())];
            g.vib_cmp = v_cmp;
            let sp = if v_cmp as i32 == wide_cmp {
                s_wide[rng.gen_range(0..s_wide.len())]
            } else {
                s_narrow[rng.gen_range(0..s_narrow.len())]
            };
            g.vib_shift = sp.min(7) as u8;
        } else if rng.gen::<f64>() < 0.30 {
            g.vibdelay = 0;
        } else {
            let raw_vstep = rng.gen_range(-4..=4);
            let vstep = if raw_vstep != 0 {
                (raw_vstep as f64 * ms_scale).round() as i32
            } else {
                0
            };
            let min_vd = ((6.0 * ms_scale).round() as i32).clamp(2, 200);
            let max_vd = ((28.0 * ms_scale).round() as i32).clamp(8, 220);
            g.vibdelay = (cur_vd + vstep).clamp(min_vd, max_vd) as u8;
            let v_cmp = cmp_pool[rng.gen_range(0..cmp_pool.len())];
            g.vib_cmp = v_cmp;
            let sp = if v_cmp as i32 == wide_cmp {
                s_wide[rng.gen_range(0..s_wide.len())]
            } else {
                s_narrow[rng.gen_range(0..s_narrow.len())]
            };
            g.vib_shift = sp.min(7) as u8;
        }
    }
    g
}

pub fn eval_single_genome(
    genome: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    let mut cand_feats = Vec::with_capacity(samples.len());
    let mut dyns = Vec::with_capacity(samples.len());
    for s in samples {
        let (wav_c, env_peak) = renderer.synthesize_genome(
            genome,
            s.midi_pitch,
            s.gate_sec as f64,
            s.velocity_dyn as f64,
            voices_mode,
            section_filter,
            true,
        );
        cand_feats.push(compute_audio_features(
            &wav_c,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            env_peak,
        ));
        dyns.push(s.velocity_dyn);
    }
    compute_patch_loss(ref_feats, &cand_feats, genome, &dyns, brightness)
}

pub fn optimize_instrument_sa(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genome: &SidGenome,
    section_filter: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
) -> (f32, f32, SidGenome) {
    let mut rng = SmallRng::seed_from_u64(task_seed);
    let mut eval_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();

    let init_loss = eval_single_genome(
        seed_genome,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        brightness,
        renderer,
    );
    eval_cache.insert(genome_cache_key(seed_genome, voices_mode, multispeed), init_loss);

    let mut global_best_genome = *seed_genome;
    let mut global_best_loss = init_loss;

    let sweep_candidates = generate_coarse_sweep_candidates(seed_genome, multispeed);
    let sweep_losses: Vec<f32> = sweep_candidates[1..]
        .par_iter()
        .map(|cand| {
            eval_single_genome(
                cand,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                brightness,
                renderer,
            )
        })
        .collect();

    let mut scored_seeds: Vec<(f32, usize, SidGenome)> = Vec::with_capacity(sweep_candidates.len());
    scored_seeds.push((init_loss, 0, *seed_genome));
    for (idx, (&sw_loss, &sw_cand)) in sweep_losses.iter().zip(sweep_candidates[1..].iter()).enumerate() {
        eval_cache.insert(genome_cache_key(&sw_cand, voices_mode, multispeed), sw_loss);
        scored_seeds.push((sw_loss, idx + 1, sw_cand));
        if sw_loss < global_best_loss {
            global_best_loss = sw_loss;
            global_best_genome = sw_cand;
        }
    }

    scored_seeds.sort_by(|a, b| {
        a.0.partial_cmp(&b.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.1.cmp(&b.1))
    });
    let n_restarts = scored_seeds.len().min(3);

    let rem_budget = iterations.saturating_sub(sweep_candidates.len()).max(24);
    let polish_budget = (rem_budget / 4).max(12);
    let anneal_budget = rem_budget.saturating_sub(polish_budget).max(12);
    let steps_per_restart = (anneal_budget / n_restarts.max(1)).max(10);
    let plateau_patience = (steps_per_restart / 2).max(10);

    let mut eval_cached = |g: &SidGenome| -> f32 {
        let ck = genome_cache_key(g, voices_mode, multispeed);
        if let Some(&v) = eval_cache.get(&ck) {
            return v;
        }
        let v = eval_single_genome(
            g,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            brightness,
            renderer,
        );
        eval_cache.insert(ck, v);
        v
    };

    for r_i in 0..n_restarts {
        let (r_loss, _, r_seed) = scored_seeds[r_i];
        let mut cur_genome = r_seed;
        let mut cur_loss = r_loss;
        let mut restart_best_loss = cur_loss;
        let mut no_improve = 0usize;

        for step_i in 0..steps_per_restart {
            let temp = (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.20);
            let cand_genome = mutate_genome(&cur_genome, &mut rng, temp, multispeed);
            let loss = eval_cached(&cand_genome);

            if loss < global_best_loss {
                global_best_loss = loss;
                global_best_genome = cand_genome;
            }
            if loss < restart_best_loss - 1e-4 {
                restart_best_loss = loss;
                no_improve = 0;
            } else {
                no_improve += 1;
            }

            let diff = ((loss - cur_loss) as f64).max(0.0);
            if loss <= cur_loss || rng.gen::<f64>() < (-diff / (0.012 * temp)).exp() {
                cur_genome = cand_genome;
                cur_loss = loss;
            }
            if no_improve >= plateau_patience {
                break;
            }
        }
    }

    let mut no_improve_polish = 0usize;
    for _ in 0..polish_budget {
        let cand_genome = mutate_genome(&global_best_genome, &mut rng, 0.20, multispeed);
        let loss = eval_cached(&cand_genome);
        if loss < global_best_loss {
            global_best_loss = loss;
            global_best_genome = cand_genome;
            no_improve_polish = 0;
        } else {
            no_improve_polish += 1;
        }
        if no_improve_polish >= 14 {
            break;
        }
    }

    (init_loss, global_best_loss, global_best_genome)
}

pub fn eval_filter_grid_parallel(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    genomes: &[SidGenome],
    filters: &[FilterSpec],
    voices_mode: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
) -> Vec<f32> {
    if samples.is_empty() || genomes.is_empty() || filters.is_empty() {
        return vec![0.0; filters.len()];
    }

    let dry_cache: Vec<(Vec<f32>, usize, bool, &SidGenome)> = samples
        .iter()
        .enumerate()
        .map(|(i, s)| {
            let g = if genomes.len() == 1 { &genomes[0] } else { &genomes[i] };
            let (dry, n_frames, has_t0, _env_peak) = renderer.synthesize_prefilter_dry(
                g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                voices_mode,
                true,
            );
            (dry, n_frames, has_t0, g)
        })
        .collect();

    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    filters
        .par_iter()
        .map(|fspec| {
            let mut cand_feats = Vec::with_capacity(samples.len());
            for (i, s) in samples.iter().enumerate() {
                let (ref dry, n_frames, has_t0, g) = dry_cache[i];
                let wav = renderer.apply_filter_to_dry(
                    dry,
                    n_frames,
                    has_t0,
                    Some(fspec),
                    g.role_ch,
                    true,
                );
                cand_feats.push(compute_audio_features(
                    &wav,
                    renderer.sr,
                    s.midi_pitch,
                    Some(s.gate_sec as f64),
                    1.0,
                ));
            }
            compute_patch_loss(ref_feats, &cand_feats, dry_cache[0].3, &dyns, brightness)
        })
        .collect()
}

pub fn compute_2note_boundary_stats(
    wav: &[f32],
    sr: u32,
    dur_sec: f64,
    p2_midi: Option<i32>,
    dc_wav: Option<&[f32]>,
) -> (f32, f32, f32, f32, f32, f32, f32, f32) {
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let n_frames = if wav.len() >= win_len {
        ((wav.len() - win_len) / hop + 1).max(4)
    } else {
        4
    };
    let req_len = (n_frames - 1) * hop + win_len;
    let mut wav_pad;
    let w_slice: &[f32] = if wav.len() < req_len {
        wav_pad = Vec::with_capacity(req_len);
        wav_pad.extend_from_slice(wav);
        wav_pad.resize(req_len, 0.0);
        &wav_pad
    } else {
        wav
    };

    let mut rms = Vec::with_capacity(n_frames);
    for f in 0..n_frames {
        let s0 = f * hop;
        let mut sum_sq = 0.0f32;
        for &v in &w_slice[s0..s0 + win_len] {
            sum_sq += v * v;
        }
        rms.push((sum_sq / win_len as f32 + 1e-8).sqrt());
    }

    let b = ((dur_sec * PAL_FPS).round() as usize).clamp(2, n_frames - 2);
    let f_n1_s = b.saturating_sub((((0.16f64).min(dur_sec * 0.45) * PAL_FPS).round() as usize).max(2));
    let f_dip0 = b.saturating_sub(1);
    let f_dip1 = n_frames.min(b + (((0.12f64).min(dur_sec * 0.40) * PAL_FPS).round() as usize).max(2));
    let f_n2_e0 = b.min(n_frames - 1);
    let f_n2_e1 = n_frames.min(b + (((0.16f64).min(dur_sec * 0.45) * PAL_FPS).round() as usize).max(2));
    let f_n2_l0 = ((1.45 * dur_sec * PAL_FPS).round() as usize).min(n_frames - 1);
    let f_n2_l1 = ((1.90 * dur_sec * PAL_FPS).round() as usize).min(n_frames).max(f_n2_l0 + 1);

    let mut pre_rms = if b > f_n1_s {
        rms[f_n1_s..b].iter().sum::<f32>() / (b - f_n1_s) as f32
    } else {
        rms[b.saturating_sub(1)]
    };
    let mut dip_rms = rms[f_dip0..f_dip1].iter().copied().fold(f32::INFINITY, f32::min);

    let s_b_hr = ((dur_sec * sr as f64).round() as usize)
        .clamp(32, wav.len().saturating_sub(16).max(32));
    let w10 = ((0.010 * sr as f64).round() as usize).max(32);
    let h5 = ((0.005 * sr as f64).round() as usize).max(16);
    if wav.len() > w10 {
        let d_lo = s_b_hr.saturating_sub((0.045f64.min(0.55 * dur_sec) * sr as f64).round() as usize);
        let d_hi = (wav.len() - w10).min(s_b_hr + (0.010 * sr as f64).round() as usize);
        if d_hi >= d_lo {
            let mut k = d_lo;
            while k <= d_hi {
                let mut sum_sq = 0.0f32;
                for &v in &wav[k..k + w10] {
                    sum_sq += v * v;
                }
                let r = (sum_sq / w10 as f32 + 1e-8).sqrt();
                if r < dip_rms {
                    dip_rms = r;
                }
                k += h5;
            }
        }
    }

    if dur_sec < 0.12 {
        let b1_s = s_b_hr.saturating_sub((0.90 * dur_sec * sr as f64).round() as usize);
        let b1_e = s_b_hr
            .saturating_sub((0.040f64.min(0.55 * dur_sec) * sr as f64).round() as usize)
            .max(b1_s + w10);
        if b1_e <= wav.len() && b1_e > b1_s + 16 {
            let mut sum_sq = 0.0f32;
            for &v in &wav[b1_s..b1_e] {
                sum_sq += v * v;
            }
            let body_rms = (sum_sq / (b1_e - b1_s) as f32 + 1e-8).sqrt();
            if body_rms > pre_rms {
                pre_rms = body_rms;
            }
        }
    }

    let n2_early = if f_n2_e1 > f_n2_e0 {
        rms[f_n2_e0..f_n2_e1].iter().sum::<f32>() / (f_n2_e1 - f_n2_e0) as f32
    } else {
        rms[f_n2_e0]
    };
    let n2_late = if f_n2_l1 > f_n2_l0 {
        rms[f_n2_l0..f_n2_l1].iter().sum::<f32>() / (f_n2_l1 - f_n2_l0) as f32
    } else {
        n2_early
    };
    let n2_jump = rms[f_n2_e0..f_n2_e1].iter().copied().fold(0.0f32, f32::max) / pre_rms.max(1e-6);

    let s_b = ((dur_sec * sr as f64).round() as usize)
        .clamp(32, wav.len().saturating_sub(16).max(32))
        .min(wav.len());
    let mut pre_end = s_b.saturating_sub((0.045f64.min(0.25 * dur_sec) * sr as f64).round() as usize).max(16).min(s_b);
    let mut pre_start = s_b.saturating_sub((0.18f64.min(0.65 * dur_sec) * sr as f64).round() as usize);
    if pre_end <= pre_start + 16 {
        pre_start = s_b.saturating_sub(s_b.min((0.12 * sr as f64).round() as usize));
        pre_end = s_b;
    }
    let n2_end = wav.len().min(s_b + ((0.025 * sr as f64).round() as usize).max(32));
    let n2_fast_end = wav.len().min(s_b + ((0.008 * sr as f64).round() as usize).max(32));

    let mut dc_win_sec = 0.006f64;
    if let Some(p2) = p2_midi {
        let f_p2 = 440.0 * 2.0f64.powf((p2 as f64 - 69.0) / 12.0);
        if f_p2 > 40.0 {
            dc_win_sec = (1.0 / f_p2).clamp(0.006, 0.025);
        }
    }
    let dc_win = ((dc_win_sec * sr as f64).round() as usize).max(32);

    let slice_rms_and_hf = |sl: &[f32]| -> (f32, f32) {
        let mut s_sq = 0.0f32;
        for &v in sl {
            s_sq += v * v;
        }
        let r = (s_sq / sl.len() as f32 + 1e-8).sqrt().max(1e-5);
        let mut d_sq = 0.0f32;
        for i in 0..sl.len().saturating_sub(1) {
            let d = sl[i + 1] - sl[i];
            d_sq += d * d;
        }
        let hf = (d_sq / sl.len().saturating_sub(1).max(1) as f32 + 1e-8).sqrt() / r;
        (r, hf)
    };

    let (n2_hf_ratio, n2_fast_burst, n2_dc_step) =
        if pre_end >= pre_start + 8 && n2_end >= s_b + 8 {
            let (rms_pre, hf_pre) = slice_rms_and_hf(&wav[pre_start..pre_end]);
            let (rms_n2, mut hf_n2) = slice_rms_and_hf(&wav[s_b..n2_end]);
            let mut fast_burst = rms_n2 / rms_pre;
            if n2_fast_end >= s_b + 8 {
                let (rms_n2_fast, hf_n2_fast) = slice_rms_and_hf(&wav[s_b..n2_fast_end]);
                hf_n2 = hf_n2.max(hf_n2_fast);
                fast_burst = fast_burst.max(rms_n2_fast / rms_pre);
            }
            let hf_ratio = hf_n2 / hf_pre.max(1e-4);

            let dc_sig = match dc_wav {
                Some(d) if d.len() == wav.len() => d,
                _ => wav,
            };
            let sl_pre_dc = &dc_sig[pre_start..pre_end];
            let mean_pre = sl_pre_dc.iter().sum::<f32>() / sl_pre_dc.len() as f32;
            let var_pre = sl_pre_dc
                .iter()
                .map(|&v| (v - mean_pre) * (v - mean_pre))
                .sum::<f32>()
                / sl_pre_dc.len() as f32;
            let ac_pre = var_pre.sqrt().max(1e-5);

            let mut dc_step = 0.0f32;
            if dc_sig.len() > dc_win {
                let dc_lo = s_b.saturating_sub((0.010 * sr as f64).round() as usize);
                let dc_hi = (dc_sig.len() - dc_win).min(s_b + (0.010 * sr as f64).round() as usize);
                let step_samp = ((0.001 * sr as f64).round() as usize).max(8);
                if dc_hi >= dc_lo {
                    let mut k = dc_lo;
                    while k <= dc_hi {
                        let m_k = dc_sig[k..k + dc_win].iter().sum::<f32>() / dc_win as f32;
                        let diff = (m_k - mean_pre).abs() / ac_pre;
                        if diff > dc_step {
                            dc_step = diff;
                        }
                        k += step_samp;
                    }
                }
            }
            (hf_ratio, fast_burst, dc_step)
        } else {
            (1.0, 1.0, 0.0)
        };

    let n1_all = &wav[..s_b];
    let n2_all = &wav[s_b..wav.len().min(s_b + s_b)];
    let n1_rms_all = if n1_all.len() >= 16 {
        (n1_all.iter().map(|&v| v * v).sum::<f32>() / n1_all.len() as f32 + 1e-8).sqrt().max(1e-5)
    } else {
        1.0
    };
    let n2_n1_rms_ratio = if n1_all.len() >= 16 && n2_all.len() >= 16 {
        (n2_all.iter().map(|&v| v * v).sum::<f32>() / n2_all.len() as f32 + 1e-8).sqrt() / n1_rms_all
    } else {
        1.0
    };

    let s_b2 = wav.len().min(s_b + s_b);
    let s_b3 = wav.len().min(s_b + s_b + s_b);
    let n3_all = &wav[s_b2..s_b3];
    let n3_n1_rms_ratio = if n1_all.len() >= 16 && n3_all.len() >= ((0.65 * s_b as f64).round() as usize).max(16) {
        (n3_all.iter().map(|&v| v * v).sum::<f32>() / n3_all.len() as f32 + 1e-8).sqrt() / n1_rms_all
    } else {
        n2_n1_rms_ratio
    };

    (
        dip_rms / pre_rms.max(1e-6),
        n2_early / n2_late.max(1e-6),
        n2_jump,
        n2_hf_ratio,
        n2_fast_burst,
        n2_dc_step,
        n2_n1_rms_ratio,
        n3_n1_rms_ratio,
    )
}

pub fn refine_legato_retrigger(
    ref_wav: &[f32],
    sample: &NoteSample,
    genome: &SidGenome,
    filter: Option<&FilterSpec>,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
) -> SidGenome {
    if ref_wav.is_empty() {
        return *genome;
    }
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_audio_features(
        ref_wav,
        sr,
        sample.midi_pitch,
        Some(sample.gate_sec as f64),
        1.0,
    );

    let dur_2n = (sample.gate_sec as f64).clamp(0.12, 0.85);
    let total_3n = (3.0 * dur_2n + 0.35).min(4.2);
    let p1 = sample.midi_pitch;
    let p2 = (sample.midi_pitch + 2).min(95);
    let dyn_2n = (sample.velocity_dyn as f64).clamp(0.1, 1.0);

    // Construct 3-note reference envelope from ref_wav at 0, dur_2n, 2*dur_2n
    let n_3n = ((total_3n * sr as f64).round() as usize).max(128);
    let mut ref_3n = vec![0.0f32; n_3n];
    let step_samp = (dur_2n * sr as f64).round() as usize;
    for k in 0..3usize {
        let start = k * step_samp;
        if start >= n_3n {
            break;
        }
        let take = ref_wav.len().min(n_3n - start);
        for i in 0..take {
            ref_3n[start + i] += ref_wav[i];
        }
    }
    let (ref_dip, ref_n2el, ref_jump, ref_hf, ref_burst, ref_dc, ref_n2n1, ref_n3n1) =
        compute_2note_boundary_stats(&ref_3n, sr, dur_2n, Some(p2), Some(&ref_3n));
    let ref_n3n2 = ref_n3n1 / ref_n2n1.max(1e-4);

    let a_cur = (genome.ad >> 4) & 0x0F;
    let d_cur = genome.ad & 0x0F;
    let s_cur = (genome.sr >> 4) & 0x0F;
    let r_cur = genome.sr & 0x0F;

    let a_cands: Vec<u8> = if a_cur < 8 {
        vec![a_cur]
    } else {
        let mut a_set = HashSet::new();
        a_set.insert(a_cur);
        a_set.insert(a_cur.saturating_sub(1));
        a_set.insert(a_cur.saturating_sub(2));
        if a_cur >= 9 {
            let settled_as: Vec<u8> = (5..a_cur)
                .filter(|&a_i| (255.0 * SID_RATE_PERIODS[a_i as usize] / 985248.4) <= 0.65 * dur_2n)
                .collect();
            if let Some(&last_s) = settled_as.last() {
                a_set.insert(last_s);
                a_set.insert(last_s.saturating_sub(1).max(5));
            } else if a_cur >= 10 {
                a_set.insert(a_cur.saturating_sub(3).max(5));
                a_set.insert(a_cur.saturating_sub(4).max(5));
            }
        }
        let mut v: Vec<u8> = a_set.into_iter().collect();
        v.sort_by(|a, b| b.cmp(a));
        v
    };

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);

    let orig_len = (genome.wt_len as usize).min(16);
    let orig_wt: Vec<(u8, u8)> = (0..orig_len)
        .map(|i| (genome.wt_wave[i], genome.wt_note[i]))
        .collect();
    let mut wt_variants: Vec<Vec<(u8, u8)>> = Vec::new();
    if !orig_wt.is_empty() {
        wt_variants.push(orig_wt.clone());
        if orig_wt.len() >= 2 && orig_wt[0].0 == 0x81 {
            let mut start = 1usize;
            while orig_wt.len() - start >= 2 && orig_wt[start].0 <= 0x0F {
                start += 1;
            }
            if start < orig_wt.len() {
                wt_variants.push(orig_wt[start..].to_vec());
            }
        }
        if orig_wt.len() >= 2 && orig_wt[0].0 != orig_wt[orig_wt.len() - 1].0 {
            let pure_sust = vec![orig_wt[orig_wt.len() - 1]];
            if !wt_variants.contains(&pure_sust) {
                wt_variants.push(pure_sust);
            }
        }
    } else {
        wt_variants.push(vec![(0x41, 0x00)]);
    }

    let mut best_g = *genome;
    let mut best_joint_loss = f32::INFINITY;
    let sample_arr = [*sample];
    let ref_feat_arr = [ref_feat];

    for wt_v in &wt_variants {
        for &a_c in &a_cands {
            let s_cands: Vec<u8> = if a_cur >= 9 && a_c < a_cur {
                let mut s_set = vec![s_cur, (s_cur + 4).max(8).min(15), 14u8];
                s_set.sort();
                s_set.dedup();
                s_set
            } else {
                vec![s_cur]
            };
            for &s_c in &s_cands {
                let mut onset_cands: Vec<(u8, u8, u8, u8)> = vec![
                    (gt_hr, 0xFF, d_cur, r_cur),
                    (gt_nohr, 0xFF, d_cur, r_cur),
                    (gt_hr, 0x09, d_cur, r_cur),
                ];
                let ad_orig = (a_c << 4) | d_cur;
                let sr_orig = (s_c << 4) | r_cur;
                if is_nohr_lfsr_safe(ad_orig, sr_orig) {
                    onset_cands.push((0x81, 0xFF, d_cur, r_cur));
                } else {
                    let r_safe = r_cur.min(a_c);
                    let d_safe = d_cur.min(r_safe);
                    onset_cands.push((0x81, 0xFF, d_safe, r_safe));
                    onset_cands.push((gt_nohr, 0xFF, d_safe, r_safe));
                }
                let mut seen_onsets = HashSet::new();
                for (gt_c, fw_c, d_c, r_c) in onset_cands {
                    if !seen_onsets.insert((gt_c, fw_c, d_c, r_c)) {
                        continue;
                    }
                    let mut cand_g = *genome;
                    set_wt_rows(&mut cand_g, wt_v);
                    cand_g.ad = (a_c << 4) | d_c;
                    cand_g.sr = (s_c << 4) | r_c;
                    cand_g.gatetimer = gt_c;
                    cand_g.firstwave = fw_c;

                    let single_l = eval_single_genome(
                        &cand_g,
                        &sample_arr,
                        &ref_feat_arr,
                        filter,
                        1,
                        brightness,
                        &renderer,
                    );

                    let dry_3n = renderer.synthesize_channel_sequence_dry(
                        &[
                            (0.0, dur_2n, &cand_g, p1, dyn_2n),
                            (dur_2n, dur_2n, &cand_g, p2, dyn_2n),
                            (2.0 * dur_2n, dur_2n, &cand_g, p1, dyn_2n),
                        ],
                        total_3n,
                    );
                    let n_fr_3n = (dry_3n.len() / renderer.samples_per_frame).max(6);
                    let wav_3n = renderer.apply_filter_to_dry(
                        &dry_3n,
                        n_fr_3n,
                        false,
                        filter,
                        cand_g.role_ch,
                        false,
                    );
                    let (c_dip, c_n2el, c_jump, c_hf, c_burst, c_dc, c_n2n1, c_n3n1) =
                        compute_2note_boundary_stats(&wav_3n, sr, dur_2n, Some(p2), Some(&dry_3n));
                    let c_n3n2 = c_n3n1 / c_n2n1.max(1e-4);

                    let reattack_pen = 2.0 * (ref_jump - c_jump - 0.15).max(0.0).powi(2);
                    let hf_crack_pen = 3.0 * (c_hf - ref_hf - 0.15).max(0.0).powi(2);
                    let burst_click_pen = 3.0 * (c_burst - ref_burst - 0.15).max(0.0).powi(2);
                    let dc_click_pen = 6.0 * (c_dc - ref_dc - 0.08).max(0.0).powi(2);
                    let max_lvl_dev = (c_n2n1 - ref_n2n1).abs().max((c_n3n1 - ref_n3n1).abs());
                    let step23_dev = (c_n3n2 - ref_n3n2).abs();
                    let runaway_pen = 5.0 * (max_lvl_dev - 0.10).max(0.0).powi(2)
                        + 3.0 * (step23_dev - 0.08).max(0.0).powi(2);
                    let hole_pen = 1.5 * (ref_dip - c_dip - 0.08).max(0.0).powi(2)
                        + 1.0 * (ref_n2el - c_n2el - 0.15).max(0.0).powi(2)
                        + reattack_pen
                        + hf_crack_pen
                        + burst_click_pen
                        + dc_click_pen
                        + runaway_pen;

                    let joint_l = single_l + hole_pen;
                    if joint_l < best_joint_loss {
                        best_joint_loss = joint_l;
                        best_g = cand_g;
                    }
                }
            }
        }
    }

    best_g
}
