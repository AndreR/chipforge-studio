use crate::loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use crate::sid_model::{
    compute_physical_gatetimers, enforce_nohr_noise_invariant, genome_uses_pulse,
    sanitize_pulsetable, FastGt2SidRenderer, FilterSpec, SidGenome,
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
