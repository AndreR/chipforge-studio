use super::seeds::clamp_cmd_setsr_invariant;
use super::variants::genome_has_mod_bits;
use super::*;
use crate::cuda_backend::{global_cuda_engine, GpuNoteJob};
use std::sync::{Arc, Mutex, OnceLock};

#[derive(Clone)]
struct GreenfieldPool {
    patches: Vec<(SidGenome, FilterSpec)>,
    feats: Vec<AudioFeatures>,
    pow_384: Vec<[f32; 384]>,
}

type PoolKey = (u32, bool, i32, i32, u16, u16, bool);
type PoolEntry = Arc<Mutex<Option<Arc<GreenfieldPool>>>>;

static GREENFIELD_POOL_CACHE: OnceLock<Mutex<HashMap<PoolKey, PoolEntry>>> =
    OnceLock::new();

#[inline]
fn has_active_mod_sweep(g: &SidGenome) -> bool {
    g.mod_sweep_ticks > 0 && g.mod_ratio_end > 0.01 && genome_has_mod_bits(g)
}

#[inline]
fn sample_mod_sweep(rng: &mut SmallRng, g: &mut SidGenome, max_r: f32, multispeed: i32) {
    const MULTS: [f32; 6] = [0.50, 0.67, 0.75, 1.33, 1.50, 2.00];
    let ms_scale = if multispeed == 0 { 0.5f64 } else { multispeed.max(1) as f64 };
    let end_mult = MULTS[rng.random_range(0..MULTS.len())];
    g.mod_ratio_end = (g.ring_mod_ratio * end_mult).clamp(0.35, max_r.max(0.35));
    let base_ticks = rng.random_range(4i32..=20i32) as f64;
    g.mod_sweep_ticks = ((base_ticks * ms_scale).round() as i32).clamp(2, 64) as u8;
}

#[inline]
fn render_patch_features_cpu(
    g: &SidGenome,
    f: &FilterSpec,
    anchor_pitch: i32,
    gate_sec: f64,
    total_sec: f64,
    renderer: &FastGt2SidRenderer,
) -> AudioFeatures {
    let sample = NoteSample {
        midi_pitch: anchor_pitch,
        gate_sec: gate_sec as f32,
        velocity_dyn: 1.0,
    };
    let f_opt = if f.filt_enabled != 0 { Some(f) } else { None };
    let (wav, env_peak, raw_peak) = super::eval::render_cross_sid_mix_exact_with_peak(
        &[(g, f_opt, 0.0, 15)],
        &sample,
        renderer,
        false,
        Some(total_sec),
    );
    compute_audio_features_with_peak(
        &wav,
        renderer.sr,
        anchor_pitch,
        Some(gate_sec),
        env_peak,
        Some(raw_peak),
        RESID_PATCH_FLAG_IS_REF,
    )
}

#[inline]
fn erb_norm_to_power(v: f32) -> f32 {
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

#[inline]
fn cutoff_hz_to_reg(hz: f32, is_6581: bool) -> u8 {
    crate::shared_opt::hz_to_gt2_cutoff_byte(hz, is_6581)
}

#[inline]
fn sample_physical_vib_params(
    rng: &mut SmallRng,
    multispeed: i32,
    hz_lo: f32,
    hz_hi: f32,
    depth_lo: f32,
    depth_hi: f32,
) -> (u8, u8) {
    let hz = rng.random_range(hz_lo..=hz_hi);
    let depth = rng.random_range(depth_lo..=depth_hi);
    super::eval::physical_vibrato_to_gt2(hz, depth, multispeed)
}

fn sample_wildcard_patch(
    rng: &mut SmallRng,
    is_drum: bool,
    f_anchor_hz: f32,
    multispeed: i32,
) -> (SidGenome, FilterSpec) {
    const ALL_WAVES: [u8; 16] = [
        0x11, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81,
        0x15, 0x35, 0x55, 0x75, 0x13, 0x23, 0x43, 0x63,
    ];
    const REL_OFFSETS: [u8; 6] = [0x00, 0x07, 0x0C, 0x13, 0x18, 0x80];
    const FILT_MODES: [u8; 7] = [0x90, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];

    let mut g = SidGenome::default();
    let ms_scale = multispeed.max(1) as u8;
    let target_len = rng.random_range(1usize..=12usize);

    let pick_wave_note = |rng: &mut SmallRng, w: u8, allow_hold: bool| -> u8 {
        if w == 0x81 || is_drum || rng.random_bool(0.25) {
            rng.random_range(0x88u8..=0xDFu8)
        } else if allow_hold {
            REL_OFFSETS[rng.random_range(0..REL_OFFSETS.len())]
        } else {
            REL_OFFSETS[rng.random_range(0..(REL_OFFSETS.len() - 1))]
        }
    };

    let w0 = ALL_WAVES[rng.random_range(0..ALL_WAVES.len())];
    g.wt_wave[0] = w0;
    g.wt_note[0] = pick_wave_note(rng, w0, false);
    let mut has_mod = (w0 & 0x06) != 0;

    for row in 1..target_len {
        let pick = rng.random_range(0..100usize);
        if pick < 25 {
            g.wt_wave[row] = (rng.random_range(1u8..=12u8) * ms_scale).clamp(1, 0x0F);
            g.wt_note[row] = 0x80;
        } else if pick < 45 {
            let cmd = [0xF1u8, 0xF2, 0xF5, 0xF6][rng.random_range(0..4)];
            g.wt_wave[row] = cmd;
            g.wt_note[row] = match cmd {
                0xF1 | 0xF2 => rng.random_range(1u8..=64u8),
                0xF5 => (rng.random_range(0u8..=7u8) << 4) | rng.random_range(0u8..=14u8),
                _ => (rng.random_range(0u8..=14u8) << 4) | rng.random_range(0u8..=13u8),
            };
        } else {
            let w = ALL_WAVES[rng.random_range(0..ALL_WAVES.len())];
            g.wt_wave[row] = w;
            g.wt_note[row] = pick_wave_note(rng, w, true);
            if (w & 0x06) != 0 {
                has_mod = true;
            }
        }
    }
    g.wt_len = target_len as u8;

    if target_len >= 2 && rng.random_bool(0.25) {
        let ls = rng.random_range(0usize..(target_len - 1));
        let loop_has_adsr = (ls..target_len).any(|i| g.wt_wave[i] == 0xF5 || g.wt_wave[i] == 0xF6);
        g.wt_loop = if !loop_has_adsr && (g.wt_wave[ls] & 0xF0) != 0x80 {
            ls as i8
        } else {
            -1
        };
    } else {
        g.wt_loop = -1;
    }

    if has_mod {
        let max_r = (3848.0 / f_anchor_hz.max(40.0)).clamp(0.35, 5.5);
        g.ring_mod_ratio = rng.random_range(0.35f32..=max_r);
        if rng.random_bool(0.35) {
            sample_mod_sweep(rng, &mut g, max_r, multispeed);
        }
    }

    let att = rng.random_range(0u8..=13u8);
    let dec = rng.random_range(0u8..=14u8);
    let sus = rng.random_range(0u8..=15u8);
    let rel = rng.random_range(0u8..=13u8);
    g.ad = (att << 4) | dec;
    g.sr = (sus << 4) | rel;
    if att >= 4 {
        g.firstwave = 0xFF;
    }

    g.pt_init = rng.random_range(0x0040u16..=0x0EC0u16);
    if rng.random_bool(0.55) {
        g.pt_att_ticks = rng.random_range(1u8..=12u8);
        g.pt_att_delta = rng.random_range(-32i8..=32i8);
    }
    if rng.random_bool(0.45) {
        g.pt_lfo_ticks = rng.random_range(4u8..=32u8);
        g.pt_lfo_speed = rng.random_range(1u8..=24u8);
    }
    if rng.random_bool(0.25) {
        g.has_vib = 1;
        g.vibdelay = rng.random_range(0u8..=16u8) * ms_scale.min(4);
        let (vc, vs) = sample_physical_vib_params(rng, multispeed, 2.5, 8.5, 8.0, 65.0);
        g.vib_cmp = vc;
        g.vib_shift = vs;
    }
    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, multispeed);

    let mut f = FilterSpec::default();
    if rng.random_bool(0.85) {
        f.filt_enabled = 1;
        f.filt_mode = FILT_MODES[rng.random_range(0..FILT_MODES.len())];
        f.filt_cutoff = rng.random_range(0u8..=255u8);
        f.filt_res = rng.random_range(0u8..=15u8);
        f.filt_voice_mask = 0x01;
        if rng.random_bool(0.35) {
            f.filt_env_start = rng.random_range(20u8..=250u8);
            f.filt_env_ticks = rng.random_range(2u8..=20u8);
            f.filt_env_step = rng.random_range(-16i8..=16i8);
        } else if rng.random_bool(0.25) {
            f.filt_lfo_ticks = rng.random_range(4u8..=24u8);
            f.filt_lfo_speed = rng.random_range(1u8..=8u8);
        }
    }
    (g, f)
}

fn sample_pool_patch(
    rng: &mut SmallRng,
    role: usize,
    f_anchor_hz: f32,
    is_6581: bool,
    multispeed: i32,
    gate_sec: f32,
) -> (SidGenome, FilterSpec) {
    if rng.random_bool(0.07) {
        return sample_wildcard_patch(rng, false, f_anchor_hz, multispeed);
    }
    let mut g = SidGenome::default();
    let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
    let is_ring = role == 3 && rng.random_bool(0.35);
    let is_sync = role == 3 && !is_ring && rng.random_bool(0.30);
    let ms_scale = multispeed.max(1) as u8;

    let mut force_filt_on = false;
    let mut filt_mode_override: Option<u8> = None;
    let mut prefer_filt_decay = false;

    let (att, dec, sus, rel) = if role == 2 && rng.random_bool(0.25) {
        // Membran- / Pauken-Pitch-Drop: optionaler tiefer Noise-Impact + 2..4 monoton fallende Halbtöne -> 0x00
        let body_w = [0x11u8, 0x21, 0x41][rng.random_range(0..3)];
        let mut row = 0usize;
        if rng.random_bool(0.55) {
            g.wt_wave[row] = 0x81;
            g.wt_note[row] = rng.random_range(0x88u8..=0xB4u8);
            row += 1;
        }
        let n_steps = rng.random_range(2usize..=4usize);
        let top = rng.random_range(5u8..=14u8);
        let steps: Vec<u8> = match n_steps {
            2 => vec![top, 0x00],
            3 => vec![top, rng.random_range(1u8..top), 0x00],
            _ => {
                let mid1 = rng.random_range(2u8..top);
                let mid2 = rng.random_range(1u8..mid1);
                vec![top, mid1, mid2, 0x00]
            }
        };
        for st in steps {
            g.wt_wave[row] = body_w;
            g.wt_note[row] = st;
            row += 1;
        }
        g.wt_len = (row as u8).clamp(1, 16);
        g.wt_loop = -1;
        filt_mode_override = Some(0x90);
        prefer_filt_decay = true;
        (
            0u8,
            rng.random_range(4u8..=10u8),
            rng.random_range(0u8..=4u8),
            rng.random_range(4u8..=10u8),
        )
    } else if !is_ring && !is_sync && rng.random_bool(0.06) {
        // Reines gefiltertes Sustain-Noise (0x81 auf 0x90..=0xDF), optional mit Gate-ON/OFF-Rotor-Loop
        let nf = rng.random_range(0x90u8..=0xDFu8);
        force_filt_on = true;
        filt_mode_override = Some([0x90u8, 0xA0, 0xC0, 0xB0][rng.random_range(0..4)]);
        if rng.random_bool(0.35) {
            let d1 = (rng.random_range(1u8..=3u8) * ms_scale).clamp(1, 0x0F);
            let d2 = (rng.random_range(1u8..=3u8) * ms_scale).clamp(1, 0x0F);
            g.wt_wave[..4].copy_from_slice(&[0x81, d1, 0x80, d2]);
            g.wt_note[..4].copy_from_slice(&[nf, 0x80, 0x80, 0x80]);
            g.wt_len = 4;
            g.wt_loop = 0;
            g.firstwave = 0xFF;
            (
                rng.random_range(0u8..=2u8),
                rng.random_range(2u8..=6u8),
                rng.random_range(10u8..=15u8),
                rng.random_range(3u8..=7u8),
            )
        } else {
            g.wt_wave[0] = 0x81;
            g.wt_note[0] = nf;
            g.wt_len = 1;
            g.wt_loop = -1;
            let att_n = if rng.random_bool(0.45) {
                rng.random_range(7u8..=13u8)
            } else {
                rng.random_range(0u8..=6u8)
            };
            if att_n >= 4 {
                g.firstwave = 0xFF;
            }
            (
                att_n,
                rng.random_range(1u8..=9u8),
                rng.random_range(8u8..=15u8),
                rng.random_range(2u8..=12u8),
            )
        }
    } else if !is_ring && !is_sync && rng.random_bool(0.065) {
        // Gezielte Orgel-Fußlagen / Mixturen (+7, +12, +19, +24, +28) auf reiner Welle
        const ORGAN_FOOTAGES: [u8; 5] = [7, 12, 19, 24, 28];
        let org_w = [0x11u8, 0x41, 0x21][rng.random_range(0..3)];
        let footage = ORGAN_FOOTAGES[rng.random_range(0..ORGAN_FOOTAGES.len())];
        if rng.random_bool(0.55) {
            let click_w = [0x41u8, 0x11, 0x81][rng.random_range(0..3)];
            let click_n = if click_w == 0x81 {
                rng.random_range(0xB0u8..=0xD4u8)
            } else if rng.random_bool(0.5) {
                19
            } else {
                12
            };
            g.wt_wave[0] = click_w;
            g.wt_note[0] = click_n;
            g.wt_wave[1] = org_w;
            g.wt_note[1] = footage;
            g.wt_len = 2;
        } else {
            g.wt_wave[0] = org_w;
            g.wt_note[0] = footage;
            g.wt_len = 1;
        }
        g.wt_loop = -1;
        (
            rng.random_range(0u8..=1u8),
            rng.random_range(0u8..=3u8),
            rng.random_range(13u8..=15u8),
            rng.random_range(2u8..=6u8),
        )
    } else if (role == 2 || role == 3) && !is_ring && !is_sync && rng.random_bool(0.05) {
        // Geloopte 2-Ton-Triller (+0 <-> +1/+2 HT mit 1..=3 * ms_scale Delay)
        let trill_w = [0x11u8, 0x41, 0x21][rng.random_range(0..3)];
        let interval = if rng.random_bool(0.5) { 1u8 } else { 2u8 };
        let d = (rng.random_range(1u8..=3u8) * ms_scale).clamp(1, 0x0F);
        g.wt_wave[..4].copy_from_slice(&[trill_w, d, trill_w, d]);
        g.wt_note[..4].copy_from_slice(&[0x00, 0x80, interval, 0x80]);
        g.wt_len = 4;
        g.wt_loop = 0;
        (
            rng.random_range(0u8..=1u8),
            rng.random_range(2u8..=6u8),
            rng.random_range(11u8..=15u8),
            rng.random_range(3u8..=8u8),
        )
    } else {
        let sust_wave = if is_ring {
            [0x15u8, 0x35, 0x55, 0x75][rng.random_range(0..4)]
        } else if is_sync {
            [0x13u8, 0x23, 0x43, 0x63][rng.random_range(0..4)]
        } else {
            match role {
                0 => [0x11u8, 0x31, 0x41, 0x51][rng.random_range(0..4)],
                1 => [0x21u8, 0x41, 0x61, 0x71][rng.random_range(0..4)],
                _ => waves[rng.random_range(0..waves.len())],
            }
        };

        // Weighted wavetable length (1..16): shorter tables more frequent than long ones
        // ~45% short (1..3), ~35% medium (4..8), ~20% long (9..16)
        let len_bucket = rng.random_range(0..100usize);
        let target_len: usize = if role == 2 {
            if len_bucket < 40 {
                rng.random_range(2..=4)
            } else if len_bucket < 80 {
                rng.random_range(5..=9)
            } else {
                rng.random_range(10..=16)
            }
        } else if len_bucket < 45 {
            rng.random_range(1..=3)
        } else if len_bucket < 80 {
            rng.random_range(4..=8)
        } else {
            rng.random_range(9..=16)
        };

        let rel_offsets = [0x80u8, 0x80, 0x80, 0x00, 0x07, 0x0C, 0x13, 0x18];
        let mut row = 0usize;

        // Optional opening transient (noise burst, pitch-offset pulse/saw, or portamento scoop)
        if target_len >= 2 && (role == 2 || rng.random_bool(0.55)) {
            if rng.random_bool(0.45) {
                g.wt_wave[row] = 0x81;
                g.wt_note[row] = rng.random_range(0x88..=0xD0);
                row += 1;
                // Optional delay after noise burst
                if row + 2 <= target_len && rng.random_bool(0.45) {
                    let d_ticks = (rng.random_range(1u8..=4u8) * ms_scale).clamp(1, 0x0F);
                    g.wt_wave[row] = d_ticks;
                    g.wt_note[row] = 0x80;
                    row += 1;
                }
            } else {
                g.wt_wave[row] = [0x41u8, 0x21, 0x61, 0x31][rng.random_range(0..4)];
                g.wt_note[row] = rel_offsets[rng.random_range(0..rel_offsets.len())];
                row += 1;
                // Optional delay after transient
                if row + 2 <= target_len && rng.random_bool(0.45) {
                    let d_ticks = (rng.random_range(1u8..=4u8) * ms_scale).clamp(1, 0x0F);
                    g.wt_wave[row] = d_ticks;
                    g.wt_note[row] = 0x80;
                    row += 1;
                }
            }
        }

        // Optional portamento scoop (0xF1/0xF2) on medium/long tables (incl. fast chirps 25..=75)
        if row + 3 <= target_len && rng.random_bool(0.22) {
            g.wt_wave[row] = if rng.random_bool(0.5) { 0xF1 } else { 0xF2 };
            g.wt_note[row] = if rng.random_bool(0.20) {
                rng.random_range(25u8..=75u8)
            } else {
                rng.random_range(3u8..=20u8)
            };
            row += 1;
            if row + 2 <= target_len {
                let d_ticks = (rng.random_range(1u8..=3u8) * ms_scale).clamp(1, 0x0F);
                g.wt_wave[row] = d_ticks;
                g.wt_note[row] = 0x80;
                row += 1;
            }
            g.wt_wave[row] = 0xF1;
            g.wt_note[row] = 0x00; // Stop portamento
            row += 1;
        }

        // Fill intermediate timbre evolution rows (waves, delays, SETAD/SETSR)
        while row + 1 < target_len {
            let pick = rng.random_range(0..100usize);
            if pick < 35 {
                // Delay row (hold current wave)
                let d_ticks = (rng.random_range(1u8..=5u8) * ms_scale).clamp(1, 0x0F);
                g.wt_wave[row] = d_ticks;
                g.wt_note[row] = 0x80;
            } else if pick < 50 {
                // Mid-note SETAD / SETSR envelope shaping
                g.wt_wave[row] = if rng.random_bool(0.55) { 0xF6 } else { 0xF5 };
                g.wt_note[row] = if g.wt_wave[row] == 0xF6 {
                    (rng.random_range(3u8..=11) << 4) | rng.random_range(4u8..=10)
                } else {
                    (rng.random_range(0u8..=3) << 4) | rng.random_range(4u8..=10)
                };
            } else {
                // Intermediate waveform / harmonic texture row
                g.wt_wave[row] = waves[rng.random_range(0..waves.len())];
                g.wt_note[row] = if rng.random_bool(0.25) {
                    rel_offsets[rng.random_range(0..rel_offsets.len())]
                } else {
                    0x80
                };
            }
            row += 1;
        }

        // Final sustain row: 0x00 or +12/+24 octave footage (~8% regular, ~25% on RingMod for Harp/Glockenspiel combos)
        let sust_note = if (is_ring && rng.random_bool(0.25)) || (!is_ring && rng.random_bool(0.08)) {
            if rng.random_bool(0.60) { 0x0C } else { 0x18 }
        } else {
            0x00
        };
        if row < 16 {
            g.wt_wave[row] = sust_wave;
            g.wt_note[row] = sust_note;
            row += 1;
        }
        let is_bell_oct = sust_note >= 0x0C;
        g.wt_len = (row as u8).clamp(1, 16);

        if g.wt_len >= 4 && rng.random_bool(0.22) {
            // Loop over the last 2..4 rows (e.g. wave/delay/harmonic shimmer)
            let span = rng.random_range(2u8..=4u8).min(g.wt_len - 1);
            let loop_start = g.wt_len - span;
            // Ensure loop doesn't start on a noise-lock or SETAD/SETSR only
            if (g.wt_wave[loop_start as usize] & 0xF0) != 0x80 {
                g.wt_loop = loop_start as i8;
            } else {
                g.wt_loop = -1;
            }
        } else {
            g.wt_loop = -1;
        }

        // Optional organic vibrato for strings, brass, leads, pads
        let vib_prob = if gate_sec >= 0.60 { 0.40 } else { 0.25 };
        if !is_ring && rng.random_bool(vib_prob) {
            g.has_vib = 1;
            g.vibdelay = rng.random_range(2u8..=12u8) * ms_scale.min(4);
            let (vc, vs) = sample_physical_vib_params(rng, multispeed, 3.0, 7.5, 8.0, 45.0);
            g.vib_cmp = vc;
            g.vib_shift = vs;
        }

        if is_ring || is_sync {
            const RATIOS: [f32; 11] = [0.5, std::f32::consts::FRAC_1_SQRT_2, 1.0, std::f32::consts::SQRT_2, 1.5, 1.5874, 2.0, 2.5, 2.756, 3.0, std::f32::consts::PI];
            let max_r = (3848.0 / f_anchor_hz.max(40.0)).min(10.0);
            let base = RATIOS[rng.random_range(0..RATIOS.len())];
            g.ring_mod_ratio = (base * rng.random_range(0.97f32..1.03f32)).clamp(0.35, max_r);
            if rng.random_bool(0.30) {
                sample_mod_sweep(rng, &mut g, max_r, multispeed);
            }
        }

        let is_perc = rng.random_bool(0.32);
        let att_r = if role == 2 || is_perc {
            0
        } else if rng.random_bool(0.15) {
            rng.random_range(7u8..=13u8)
        } else {
            rng.random_range(0u8..=6u8)
        };
        let dec_r = if is_perc {
            rng.random_range(4u8..=11u8)
        } else {
            rng.random_range(2u8..=10u8)
        };
        let sus_r = if is_perc {
            rng.random_range(0u8..=4u8)
        } else {
            rng.random_range(5u8..=15u8)
        };
        let rel_r = if is_ring && is_bell_oct {
            rng.random_range(10u8..=13u8)
        } else if is_ring || is_sync || is_bell_oct {
            rng.random_range(3u8..=13u8)
        } else {
            rng.random_range(3u8..=10u8)
        };
        (att_r, dec_r, sus_r, rel_r)
    };

    g.ad = (att << 4) | dec;
    g.sr = (sus << 4) | rel;
    g.pt_init = rng.random_range(0x0100u16..=0x0E80u16);
    g.pt_att_ticks = rng.random_range(0..=6);
    g.pt_att_delta = rng.random_range(-24..=24);
    if rng.random_bool(0.30) {
        g.pt_lfo_ticks = rng.random_range(6..=20);
        g.pt_lfo_speed = rng.random_range(4..=18);
    }
    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, multispeed);

    let mut f = FilterSpec::default();
    let use_filt = if force_filt_on {
        true
    } else if prefer_filt_decay {
        rng.random_bool(0.85)
    } else {
        match role {
            0 => rng.random_bool(0.85),
            1 => rng.random_bool(0.90),
            _ => rng.random_bool(0.75),
        }
    };
    if use_filt {
        f.filt_enabled = 1;
        f.filt_mode = filt_mode_override.unwrap_or_else(|| match role {
            0 => 0x90,
            1 => [0xA0u8, 0xC0, 0xB0, 0xD0][rng.random_range(0..4)],
            _ => [0x90u8, 0xA0, 0xC0, 0xB0, 0xD0][rng.random_range(0..5)],
        });
        let (lo_hz, hi_hz) = if prefer_filt_decay {
            (80.0f32, (6.0 * f_anchor_hz).clamp(240.0, 3000.0))
        } else {
            match role {
                0 => (80.0f32, (4.0 * f_anchor_hz).clamp(160.0, 2000.0)),
                1 => ((2.0 * f_anchor_hz).clamp(400.0, 8000.0), 10000.0f32),
                _ => (60.0f32, 10000.0f32),
            }
        };
        let cut_hz = rng.random_range(lo_hz.ln()..hi_hz.ln()).exp();
        f.filt_cutoff = cutoff_hz_to_reg(cut_hz, is_6581);
        f.filt_res = rng.random_range(0..=14);
        f.filt_voice_mask = 0x01;
        if prefer_filt_decay {
            if rng.random_bool(0.60) {
                f.filt_env_start = rng.random_range(80..=220);
                f.filt_env_ticks = rng.random_range(3..=14);
                f.filt_env_step = rng.random_range(-16..=-3);
            }
        } else if rng.random_bool(0.45) {
            f.filt_env_start = rng.random_range(60..=240);
            f.filt_env_ticks = rng.random_range(3..=16);
            f.filt_env_step = rng.random_range(-14..=10);
        } else if rng.random_bool(0.30) {
            // Multi-stage filter mode/cutoff transition (mutually exclusive with env/LFO)
            f.filt_stage2_delay = rng.random_range(2..=7);
            f.filt_stage2_mode = if role == 1 {
                [0xA0u8, 0xC0, 0x90][rng.random_range(0..3)]
            } else {
                0x90
            };
            f.filt_stage2_cutoff = rng.random_range(24..=200);
            f.filt_stage2_res_mask = ((rng.random_range(0u8..=12)) << 4) | 0x01;
        } else if rng.random_bool(0.25) {
            f.filt_lfo_ticks = rng.random_range(6..=18);
            f.filt_lfo_speed = rng.random_range(2..=12);
        }
    }
    (g, f)
}

fn render_pool_patches(
    renderer: &FastGt2SidRenderer,
    patches: &[(SidGenome, FilterSpec)],
    anchor_pitch: i32,
    gate_sec: f64,
    total_sec: f64,
) -> Option<Vec<AudioFeatures>> {
    // Match build_voice_frames_ex's internal total_sec clamp [gate_sec + 0.12, gate_sec + 0.45]
    let total_sec = total_sec.clamp(gate_sec + 0.12, gate_sec + 0.45);
    let n_frames = ((total_sec * renderer.eff_fps).round() as usize).max(6);
    let spf = ((renderer.sr as f64 / renderer.eff_fps).round() as usize).max(16);
    let n_out = n_frames * spf;
    if let Some(cuda) = global_cuda_engine() {
        // Route dynamic RM/Sync ratio-sweep patches to exact CPU rendering because
        // `GpuNoteJob` / `resid_fp_batch.cu` only accept a static scalar `ring_mod_ratio`.
        let mut gpu_indices: Vec<usize> = Vec::with_capacity(patches.len());
        let mut cpu_indices: Vec<usize> = Vec::new();
        let mut jobs = Vec::with_capacity(patches.len());
        for (idx, (g, f)) in patches.iter().enumerate() {
            if has_active_mod_sweep(g) {
                cpu_indices.push(idx);
                continue;
            }
            gpu_indices.push(idx);
            let vf = renderer.build_voice_frames_ex(
                g,
                anchor_pitch,
                gate_sec,
                1.0,
                1,
                true,
                None,
                Some(total_sec),
                0.0,
            );
            let nf = vf.n_frames;
            let voice_bit = 1u8 << (g.role_ch & 0x07);
            let voice_is_filtered = crate::sid_model::filter_is_active_for_voice_bit(f, voice_bit);
            let (frame_cut, frame_res, mut frame_fmode) =
                renderer.compute_filter_frames_raw(if voice_is_filtered { Some(f) } else { None }, nf, anchor_pitch);
            if voice_is_filtered {
                crate::sid_model::normalize_fmode_for_single_voice(&mut frame_fmode, voice_bit);
            }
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
                trim_test_f0: vf.has_test_f0,
                ring_mod_ratio: g.ring_mod_ratio,
            });
        }
        let mut out: Vec<Option<AudioFeatures>> = vec![None; patches.len()];
        if !jobs.is_empty() {
            let pitches = vec![anchor_pitch; jobs.len()];
            let gates = vec![Some(gate_sec); jobs.len()];
            let gpu_feats = cuda
                .render_fused_features_batch(
                    &jobs,
                    &pitches,
                    &gates,
                    None,
                    crate::cuda_backend::FusedBatchConfig {
                        sample_rate: renderer.sr,
                        is_6581: renderer.is_6581,
                        aa_decimation: false,
                        n_frames,
                        samples_per_frame: spf,
                        n_out_samples: n_out,
                        peak_norm: true,
                    },
                )
                .ok()?;
            for (orig_idx, feat) in gpu_indices.into_iter().zip(gpu_feats) {
                out[orig_idx] = Some(feat);
            }
        }
        if !cpu_indices.is_empty() {
            let cpu_feats: Vec<AudioFeatures> = cpu_indices
                .par_iter()
                .map(|&idx| {
                    let (ref g, ref f) = patches[idx];
                    render_patch_features_cpu(g, f, anchor_pitch, gate_sec, total_sec, renderer)
                })
                .collect();
            for (orig_idx, feat) in cpu_indices.into_iter().zip(cpu_feats) {
                out[orig_idx] = Some(feat);
            }
        }
        out.into_iter().collect()
    } else {
        let feats: Vec<AudioFeatures> = patches
            .par_iter()
            .map(|(g, f)| {
                render_patch_features_cpu(g, f, anchor_pitch, gate_sec, total_sec, renderer)
            })
            .collect();
        Some(feats)
    }
}

fn get_or_build_pool(
    renderer: &FastGt2SidRenderer,
    multispeed: i32,
    anchor_pitch: i32,
    gate_sec: f64,
    total_sec: f64,
    is_drum: bool,
) -> Option<Arc<GreenfieldPool>> {
    let total_sec = total_sec.clamp(gate_sec + 0.12, gate_sec + 0.45);
    let gate_ms = (gate_sec.clamp(0.05, 5.0) * 1000.0).round() as u16;
    let total_ms = (total_sec.clamp(0.10, 6.0) * 1000.0).round() as u16;
    let key: PoolKey = (
        renderer.sr,
        renderer.is_6581,
        multispeed,
        anchor_pitch,
        gate_ms,
        total_ms,
        is_drum,
    );
    let cache = GREENFIELD_POOL_CACHE.get_or_init(|| Mutex::new(HashMap::new()));
    let slot = {
        let mut guard = cache.lock().ok()?;
        if guard.len() >= 24 && !guard.contains_key(&key) {
            guard.clear();
        }
        Arc::clone(
            guard
                .entry(key)
                .or_insert_with(|| Arc::new(Mutex::new(None))),
        )
    };

    let mut slot_guard = slot.lock().ok()?;
    if let Some(hit) = slot_guard.as_ref() {
        return Some(Arc::clone(hit));
    }

    const POOL_N: usize = 1536;
    let f_anchor_hz = 440.0f32 * 2.0f32.powf((anchor_pitch as f32 - 69.0) / 12.0);
    let mut rng = SmallRng::seed_from_u64(
        0x6F3E_8580_u64
            ^ ((renderer.sr as u64) << 16)
            ^ ((anchor_pitch as u64) << 8)
            ^ (multispeed as u64)
            ^ ((gate_ms as u64) << 24)
            ^ if is_drum { 0xD400_0000_u64 } else { 0 },
    );
    let mut patches = Vec::with_capacity(POOL_N);
    for k in 0..POOL_N {
        let (g, f) = if is_drum {
            sample_drum_pool_patch(&mut rng, k % 6, renderer.is_6581, multispeed)
        } else {
            sample_pool_patch(
                &mut rng,
                k % 4,
                f_anchor_hz,
                renderer.is_6581,
                multispeed,
                gate_sec as f32,
            )
        };
        patches.push((g, f));
    }

    let feats = render_pool_patches(renderer, &patches, anchor_pitch, gate_sec, total_sec)?;
    let pow_384: Vec<[f32; 384]> = feats.iter().map(feature_power_384).collect();
    let pool = Arc::new(GreenfieldPool {
        patches,
        feats,
        pow_384,
    });
    *slot_guard = Some(Arc::clone(&pool));
    Some(pool)
}

fn select_diverse_k(
    pool: &GreenfieldPool,
    t_erb: &[f32],
    t_pow: &[f32; 384],
    gamma: &[f32; 384],
    per_mask: usize,
) -> Vec<usize> {
    let n_pool = pool.patches.len();
    let mut s_low = Vec::with_capacity(n_pool);
    let mut s_high = Vec::with_capacity(n_pool);
    let mut s_att = Vec::with_capacity(n_pool);
    let mut s_under = Vec::with_capacity(n_pool);

    for i in 0..n_pool {
        let p = &pool.pow_384[i];
        let pf = &pool.feats[i];
        let mut e_low = 0.0f32;
        let mut e_high = 0.0f32;
        let mut e_att = 0.0f32;
        let mut e_under = 0.0f32;
        for t in 0..16 {
            let row = t * 24;
            for b in 0..24 {
                let d = pf.erb_grid_16x24[row + b] - t_erb[row + b];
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

    let mut k_idx = Vec::with_capacity(per_mask * 4);
    let mut used = vec![false; n_pool];
    for list in [&s_low, &s_high, &s_att, &s_under] {
        let mut added = 0;
        for &(_, idx) in list {
            if !used[idx] {
                used[idx] = true;
                k_idx.push(idx);
                added += 1;
                if added == per_mask {
                    break;
                }
            }
        }
    }
    k_idx
}

fn rank_all_pairs(
    pool: &GreenfieldPool,
    k_idx: &[usize],
    t_erb: &[f32],
    t_pow: &[f32; 384],
    gamma: &[f32; 384],
) -> Vec<(f32, usize, usize, u8, u8)> {
    let k_len = k_idx.len();
    let mut p_tilde: Vec<[f32; 384]> = Vec::with_capacity(k_len);
    let mut g_diag = Vec::with_capacity(k_len);
    let mut b_rhs = Vec::with_capacity(k_len);
    let mut t_tilde = [0.0f32; 384];
    for b in 0..384 {
        t_tilde[b] = gamma[b] * t_pow[b];
    }
    for &idx in k_idx {
        let mut pt = [0.0f32; 384];
        let mut gd = 0.0f32;
        let mut br = 0.0f32;
        for b in 0..384 {
            let v = gamma[b] * pool.pow_384[idx][b];
            pt[b] = v;
            gd += v * v;
            br += v * t_tilde[b];
        }
        p_tilde.push(pt);
        g_diag.push(gd.max(1e-12));
        b_rhs.push(br);
    }

    let mut top_pairs: Vec<(f32, usize, usize, u8, u8)> = Vec::with_capacity(4096);
    for i in 0..k_len {
        let g11 = g_diag[i];
        let b1 = b_rhs[i];
        let pt1 = &p_tilde[i];
        let p1 = &pool.pow_384[k_idx[i]];
        for j in (i + 1)..k_len {
            let g22 = g_diag[j];
            let b2 = b_rhs[j];
            let pt2 = &p_tilde[j];
            let p2 = &pool.pow_384[k_idx[j]];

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
                let mut row_max_arr = [1e-9f32; 16];
                let mut t_row_max_arr = [1e-9f32; 16];
                let mut mix_peak = 1e-4f32;
                let mut t_peak = 1e-4f32;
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
                    row_max_arr[t] = row_max;
                    t_row_max_arr[t] = t_row_max;
                    mix_peak = mix_peak.max(row_max.sqrt());
                    t_peak = t_peak.max(t_row_max.sqrt());

                    for b in 0..24 {
                        let pm = a1 * p1[row + b] + a2 * p2[row + b];
                        let db_norm = power_ratio_to_erb_norm(pm / row_max);
                        let d = db_norm - t_erb[row + b];
                        err += if d > 0.0 { 3.0 * d * d } else { d * d };
                    }
                }
                let inv_mix_peak = 1.0 / mix_peak;
                let inv_t_peak = 1.0 / t_peak;
                for t in 0..16 {
                    let e_m = (row_max_arr[t].sqrt() * inv_mix_peak).max(1e-4);
                    let e_t = (t_row_max_arr[t].sqrt() * inv_t_peak).max(1e-4);
                    let e_diff = (e_m / e_t).ln();
                    env_err += e_diff * e_diff;
                }
                let total_err = (err / 384.0) * 10.0 + (env_err / 16.0) * 1.5;
                if total_err < best_v_err {
                    best_v_err = total_err;
                    best_v1 = v1;
                    best_v2 = v2;
                }
            }
            top_pairs.push((best_v_err, k_idx[i], k_idx[j], best_v1, best_v2));
        }
    }
    top_pairs.sort_by(|a, b| a.0.total_cmp(&b.0));
    top_pairs
}

fn build_pool_with_extra(
    renderer: &FastGt2SidRenderer,
    multispeed: i32,
    anchor_pitch: i32,
    gate_sec: f64,
    total_sec: f64,
    is_drum: bool,
    extra_seeds: &[(SidGenome, FilterSpec)],
) -> Option<(GreenfieldPool, usize)> {
    let base_arc = get_or_build_pool(renderer, multispeed, anchor_pitch, gate_sec, total_sec, is_drum)?;
    let base_len = base_arc.patches.len();
    if extra_seeds.is_empty() {
        return Some(((*base_arc).clone(), base_len));
    }

    let mut pool = (*base_arc).clone();
    let take = extra_seeds.len().min(64);
    let patches: Vec<(SidGenome, FilterSpec)> = extra_seeds.iter().copied().take(take).collect();
    if let Some(extra_feats) = render_pool_patches(renderer, &patches, anchor_pitch, gate_sec, total_sec) {
        for (i, feat) in extra_feats.into_iter().enumerate() {
            pool.pow_384.push(feature_power_384(&feat));
            pool.feats.push(feat);
            pool.patches.push(patches[i]);
        }
    }
    Some((pool, base_len))
}

fn select_diverse_k_with_extra(
    pool: &GreenfieldPool,
    t_erb: &[f32],
    t_pow: &[f32; 384],
    gamma: &[f32; 384],
    per_mask: usize,
    base_len: usize,
) -> Vec<usize> {
    let mut k_idx = select_diverse_k(pool, t_erb, t_pow, gamma, per_mask);
    if pool.patches.len() > base_len {
        for idx in base_len..pool.patches.len().min(base_len + 24) {
            if !k_idx.contains(&idx) {
                k_idx.push(idx);
            }
        }
    }
    k_idx
}

pub(crate) fn try_greenfield_cross2v_pairs_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    current_best_loss: f32,
    extra_seeds: &[(SidGenome, FilterSpec)],
) -> Option<(f32, SidGenome, FilterSpec, SidGenome, FilterSpec, u8)> {
    if samples.is_empty() || ref_feats.is_empty() {
        return None;
    }
    let anchor_pitch = samples[0].midi_pitch;
    let gate_sec = (samples[0].gate_sec as f64).clamp(0.08, 2.5);
    let total_sec = (gate_sec * 1.55).max(gate_sec + 0.30).min(3.0);
    let (pool, base_len) = build_pool_with_extra(renderer, multispeed, anchor_pitch, gate_sec, total_sec, false, extra_seeds)?;

    let t_feat = &ref_feats[0];
    let t_pow = feature_power_384(t_feat);
    let max_t = t_pow.iter().copied().fold(1e-6f32, f32::max);
    let eps = 0.03 * max_t;
    let mut gamma = [0.0f32; 384];
    for b in 0..384 {
        gamma[b] = (t_pow[b] + eps).powf(-0.85);
    }

    let k_idx = select_diverse_k_with_extra(&pool, &t_feat.erb_grid_16x24, &t_pow, &gamma, 48, base_len);
    let top_pairs = rank_all_pairs(&pool, &k_idx, &t_feat.erb_grid_16x24, &t_pow, &gamma);

    let mut best_loss = current_best_loss;
    let mut best_res: Option<(f32, SidGenome, FilterSpec, SidGenome, FilterSpec, u8)> = None;
    for &(_, idx1, idx2, v1, v2) in top_pairs.iter().take(8) {
        let (g1, f1, g2, f2, v_min) = if v1 >= v2 {
            (
                pool.patches[idx1].0,
                pool.patches[idx1].1,
                pool.patches[idx2].0,
                pool.patches[idx2].1,
                v2,
            )
        } else {
            (
                pool.patches[idx2].0,
                pool.patches[idx2].1,
                pool.patches[idx1].0,
                pool.patches[idx1].1,
                v1,
            )
        };
        let f1_opt = active_filter_opt(&f1);
        let f2_opt = active_filter_opt(&f2);
        let l = eval_cross_sid_layers_ms_ex(
            &[(&g1, f1_opt, 0.0, 15), (&g2, f2_opt, 0.0, v_min)],
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            false,
        );
        if l < best_loss {
            best_loss = l;
            best_res = Some((l, g1, f1, g2, f2, v_min));
        }
    }
    best_res
}

pub(crate) fn build_greenfield_cross3v_beam_seeds_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    extra_seeds: &[(SidGenome, FilterSpec)],
) -> Vec<[super::cross_sid::CrossSidLayerSpec; 3]> {
    if samples.is_empty() || ref_feats.is_empty() {
        return Vec::new();
    }
    let anchor_pitch = samples[0].midi_pitch;
    let gate_sec = (samples[0].gate_sec as f64).clamp(0.08, 2.5);
    let total_sec = (gate_sec * 1.55).max(gate_sec + 0.30).min(3.0);
    let Some((pool, base_len)) = build_pool_with_extra(renderer, multispeed, anchor_pitch, gate_sec, total_sec, false, extra_seeds) else {
        return Vec::new();
    };

    let t_feat = &ref_feats[0];
    let t_pow = feature_power_384(t_feat);
    let max_t = t_pow.iter().copied().fold(1e-6f32, f32::max);
    let eps = 0.03 * max_t;
    let mut gamma = [0.0f32; 384];
    for b in 0..384 {
        gamma[b] = (t_pow[b] + eps).powf(-0.85);
    }

    let k_idx = select_diverse_k_with_extra(&pool, &t_feat.erb_grid_16x24, &t_pow, &gamma, 48, base_len);
    let top_pairs = rank_all_pairs(&pool, &k_idx, &t_feat.erb_grid_16x24, &t_pow, &gamma);

    // Beam: Top-24 2V pairs x all 192 3rd voices -> closed-form v3 against remaining residual
    let mut triples: Vec<(f32, usize, usize, usize, u8, u8, u8)> = Vec::with_capacity(512);
    for &(_, idx1, idx2, v1, v2) in top_pairs.iter().take(24) {
        let a1 = (v1 as f32 / 15.0).powi(2);
        let a2 = (v2 as f32 / 15.0).powi(2);
        let p1 = &pool.pow_384[idx1];
        let p2 = &pool.pow_384[idx2];

        let mut p_mix2 = [0.0f32; 384];
        let mut r_tilde = [0.0f32; 384];
        for b in 0..384 {
            let pm = a1 * p1[b] + a2 * p2[b];
            p_mix2[b] = pm;
            r_tilde[b] = gamma[b] * (t_pow[b] - pm).max(0.0);
        }

        for &idx3 in &k_idx {
            if idx3 == idx1 || idx3 == idx2 {
                continue;
            }
            let p3 = &pool.pow_384[idx3];
            let mut num = 0.0f32;
            let mut den = 1e-12f32;
            for b in 0..384 {
                let pt3 = gamma[b] * p3[b];
                num += pt3 * r_tilde[b];
                den += pt3 * pt3;
            }
            let w3 = (num / den).max(0.0);
            let v3_star = ((15.0 * w3.sqrt()).round() as i32).clamp(1, 15) as u8;
            let a3 = (v3_star as f32 / 15.0).powi(2);

            let mut err = 0.0f32;
            let mut env_err = 0.0f32;
            let mut row_max_arr = [1e-9f32; 16];
            let mut t_row_max_arr = [1e-9f32; 16];
            let mut mix_peak = 1e-4f32;
            let mut t_peak = 1e-4f32;
            for t in 0..16 {
                let row = t * 24;
                let mut row_max = 1e-9f32;
                let mut t_row_max = 1e-9f32;
                for b in 0..24 {
                    let pm = p_mix2[row + b] + a3 * p3[row + b];
                    if pm > row_max {
                        row_max = pm;
                    }
                    if t_pow[row + b] > t_row_max {
                        t_row_max = t_pow[row + b];
                    }
                }
                row_max_arr[t] = row_max;
                t_row_max_arr[t] = t_row_max;
                mix_peak = mix_peak.max(row_max.sqrt());
                t_peak = t_peak.max(t_row_max.sqrt());

                for b in 0..24 {
                    let pm = p_mix2[row + b] + a3 * p3[row + b];
                    let db_norm = power_ratio_to_erb_norm(pm / row_max);
                    let d = db_norm - t_feat.erb_grid_16x24[row + b];
                    err += if d > 0.0 { 3.0 * d * d } else { d * d };
                }
            }
            let inv_mix_peak = 1.0 / mix_peak;
            let inv_t_peak = 1.0 / t_peak;
            for t in 0..16 {
                let e_m = (row_max_arr[t].sqrt() * inv_mix_peak).max(1e-4);
                let e_t = (t_row_max_arr[t].sqrt() * inv_t_peak).max(1e-4);
                let e_diff = (e_m / e_t).ln();
                env_err += e_diff * e_diff;
            }
            let total_err = (err / 384.0) * 10.0 + (env_err / 16.0) * 1.5;
            triples.push((total_err, idx1, idx2, idx3, v1, v2, v3_star));
        }
    }
    triples.sort_by(|a, b| a.0.total_cmp(&b.0));

    // Exact reSID-fp verification of Top-4 diverse triples -> return Top-2
    let mut evaluated: Vec<(f32, [super::cross_sid::CrossSidLayerSpec; 3])> = Vec::with_capacity(4);
    for &(_, i1, i2, i3, v1, v2, v3) in triples.iter().take(4) {
        let (g1, f1) = pool.patches[i1];
        let (g2, f2) = pool.patches[i2];
        let (g3, f3) = pool.patches[i3];
        let l = eval_cross_sid_layers_ms_ex(
            &[
                (&g1, active_filter_opt(&f1), 0.0, v1),
                (&g2, active_filter_opt(&f2), 0.0, v2),
                (&g3, active_filter_opt(&f3), 0.0, v3),
            ],
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            false,
        );
        evaluated.push((
            l,
            [
                super::cross_sid::CrossSidLayerSpec {
                    genome: g1,
                    filter: f1,
                    detune_cents: 0.0,
                    vol: v1,
                },
                super::cross_sid::CrossSidLayerSpec {
                    genome: g2,
                    filter: f2,
                    detune_cents: 0.0,
                    vol: v2,
                },
                super::cross_sid::CrossSidLayerSpec {
                    genome: g3,
                    filter: f3,
                    detune_cents: 0.0,
                    vol: v3,
                },
            ],
        ));
    }
    evaluated.sort_by(|a, b| a.0.total_cmp(&b.0));
    evaluated.into_iter().take(2).map(|(_, s)| s).collect()
}

pub fn pack_erb_sig444(f: &AudioFeatures) -> [f32; 444] {
    let mut out = [0.0f32; 444];
    out[0..384].copy_from_slice(&f.erb_grid_16x24);
    out[384..432].copy_from_slice(&f.sust_fine_spec);
    out[432] = f.rms.first().copied().unwrap_or(f.sust_early_rms).max(0.01);
    out[433] = f.sust_early_rms.max(0.01);
    out[434] = f.sust_late_rms.max(0.01);
    out[435] = f.rel_rms.max(0.01);
    let vib_c = if f.sust_vib_cents.is_finite() {
        f.sust_vib_cents.max(0.0)
    } else {
        0.0
    };
    out[436] = (vib_c / 50.0).clamp(0.0, 3.0);
    out[437] = if vib_c >= 3.0 && f.vib_rate_hz.is_finite() {
        (f.vib_rate_hz / 12.0).clamp(0.0, 2.0)
    } else {
        0.0
    };
    let (t50_norm, t90_norm) = if f.rms.is_empty() {
        (0.0, 0.0)
    } else {
        let gate_len = f.gate_frames.clamp(1, f.rms.len());
        let gate_rms = &f.rms[..gate_len];
        let peak_gate = gate_rms.iter().copied().fold(0.0f32, f32::max).max(1e-4);
        let t50 = gate_rms
            .iter()
            .position(|&v| v >= 0.50 * peak_gate)
            .unwrap_or(gate_len) as f32;
        let t90 = gate_rms
            .iter()
            .position(|&v| v >= 0.90 * peak_gate)
            .unwrap_or(gate_len) as f32;
        let denom = gate_len as f32;
        ((t50 / denom).clamp(0.0, 1.0), (t90 / denom).clamp(0.0, 1.0))
    };
    out[438] = t50_norm;
    out[439] = t90_norm;
    let mut h14 = [0.0f32; 4];
    for i in 0..4 {
        let v = 0.45 * f.sust_harm_early[i] + 0.55 * f.sust_harm_late[i];
        h14[i] = if v.is_finite() { v.max(0.0) } else { 0.0 };
    }
    let h_max = h14.iter().copied().fold(0.0f32, f32::max);
    if h_max > 1e-4 {
        for i in 0..4 {
            out[440 + i] = (h14[i] / h_max).clamp(0.0, 1.0);
        }
    }
    out
}

#[inline]
fn hash_patch_64(g: &SidGenome, f: &FilterSpec) -> u64 {
    let mut h: u64 = 0xcbf2_9ce4_8422_2325;
    let mix = |h: &mut u64, b: u8| {
        *h ^= b as u64;
        *h = h.wrapping_mul(0x0000_0100_0000_01b3);
    };
    mix(&mut h, g.ad);
    mix(&mut h, g.sr);
    mix(&mut h, g.gatetimer);
    mix(&mut h, g.firstwave);
    mix(&mut h, g.wt_len);
    mix(&mut h, g.wt_loop as u8);
    for i in 0..(g.wt_len as usize).min(16) {
        mix(&mut h, g.wt_wave[i]);
        mix(&mut h, g.wt_note[i]);
    }
    for b in g.pt_init.to_le_bytes() {
        mix(&mut h, b);
    }
    mix(&mut h, g.pt_att_ticks);
    mix(&mut h, g.pt_att_delta as u8);
    mix(&mut h, g.pt_lfo_ticks);
    mix(&mut h, g.pt_lfo_speed);
    mix(&mut h, g.pt_len);
    mix(&mut h, g.pt_loop as u8);
    for i in 0..(g.pt_len as usize).min(16) {
        mix(&mut h, g.pt_l[i]);
        mix(&mut h, g.pt_r[i]);
    }
    mix(&mut h, g.has_vib);
    mix(&mut h, g.vibdelay);
    mix(&mut h, g.vib_cmp);
    mix(&mut h, g.vib_shift);
    for b in g.ring_mod_ratio.to_bits().to_le_bytes() {
        mix(&mut h, b);
    }
    if genome_has_mod_bits(g) {
        for b in g.mod_ratio_end.to_bits().to_le_bytes() {
            mix(&mut h, b);
        }
        mix(&mut h, g.mod_sweep_ticks);
    }
    mix(&mut h, f.filt_enabled);
    if f.filt_enabled != 0 {
        mix(&mut h, f.filt_mode);
        mix(&mut h, f.filt_voice_mask);
        mix(&mut h, f.filt_cutoff);
        mix(&mut h, f.filt_res);
        mix(&mut h, f.filt_env_start);
        mix(&mut h, f.filt_env_ticks);
        mix(&mut h, f.filt_env_step as u8);
        mix(&mut h, f.filt_stage2_delay);
        mix(&mut h, f.filt_stage2_mode);
        mix(&mut h, f.filt_stage2_cutoff);
        mix(&mut h, f.filt_stage2_res_mask);
        mix(&mut h, f.filt_lfo_ticks);
        mix(&mut h, f.filt_lfo_speed);
    }
    h
}

pub struct DiscoverHit {
    pub target_idx: u32,
    pub score: f32,
    pub patch_hash: u64,
    pub genome: SidGenome,
    pub filter: FilterSpec,
    pub is_ringmod_or_sync: u8,
}

#[allow(clippy::too_many_arguments)]
fn render_discover_features(
    patches: &[(SidGenome, FilterSpec)],
    anchor_pitch: i32,
    gate_sec: f64,
    total_sec: f64,
    sr: u32,
    is_6581: bool,
    renderer: &FastGt2SidRenderer,
    n_frames: usize,
    spf: usize,
    n_out: usize,
) -> Option<Vec<AudioFeatures>> {
    if patches.is_empty() {
        return Some(Vec::new());
    }
    if let Some(cuda) = global_cuda_engine() {
        let mut gpu_indices: Vec<usize> = Vec::with_capacity(patches.len());
        let mut cpu_indices: Vec<usize> = Vec::new();
        let mut jobs = Vec::with_capacity(patches.len());
        for (idx, (g, f)) in patches.iter().enumerate() {
            if has_active_mod_sweep(g) {
                cpu_indices.push(idx);
                continue;
            }
            gpu_indices.push(idx);
            let vf = renderer.build_voice_frames_ex(
                g,
                anchor_pitch,
                gate_sec,
                1.0,
                1,
                true,
                None,
                Some(total_sec),
                0.0,
            );
            let nf = vf.n_frames;
            let voice_bit = 1u8 << (g.role_ch & 0x07);
            let voice_is_filtered = crate::sid_model::filter_is_active_for_voice_bit(f, voice_bit);
            let (frame_cut, frame_res, mut frame_fmode) =
                renderer.compute_filter_frames_raw(if voice_is_filtered { Some(f) } else { None }, nf, anchor_pitch);
            if voice_is_filtered {
                crate::sid_model::normalize_fmode_for_single_voice(&mut frame_fmode, voice_bit);
            }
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
                trim_test_f0: vf.has_test_f0,
                ring_mod_ratio: g.ring_mod_ratio,
            });
        }
        let mut out: Vec<Option<AudioFeatures>> = vec![None; patches.len()];
        if !jobs.is_empty() {
            let pitches = vec![anchor_pitch; jobs.len()];
            let gates = vec![Some(gate_sec); jobs.len()];
            let gpu_feats = cuda
                .render_fused_features_batch(
                    &jobs,
                    &pitches,
                    &gates,
                    None,
                    crate::cuda_backend::FusedBatchConfig {
                        sample_rate: sr,
                        is_6581,
                        aa_decimation: false,
                        n_frames,
                        samples_per_frame: spf,
                        n_out_samples: n_out,
                        peak_norm: true,
                    },
                )
                .ok()?;
            for (orig_idx, feat) in gpu_indices.into_iter().zip(gpu_feats) {
                out[orig_idx] = Some(feat);
            }
        }
        if !cpu_indices.is_empty() {
            let cpu_feats: Vec<AudioFeatures> = cpu_indices
                .par_iter()
                .map(|&idx| {
                    let (ref g, ref f) = patches[idx];
                    render_patch_features_cpu(g, f, anchor_pitch, gate_sec, total_sec, renderer)
                })
                .collect();
            for (orig_idx, feat) in cpu_indices.into_iter().zip(cpu_feats) {
                out[orig_idx] = Some(feat);
            }
        }
        out.into_iter().collect()
    } else {
        Some(
            patches
                .par_iter()
                .map(|(g, f)| {
                    render_patch_features_cpu(g, f, anchor_pitch, gate_sec, total_sec, renderer)
                })
                .collect(),
        )
    }
}

#[inline]
fn score_discover_sig(c_sig: &[f32; 444], t_sig: &[f32]) -> f32 {
    let mut erb_err = 0.0f32;
    for i in 0..384 {
        let d = c_sig[i] - t_sig[i];
        erb_err += if d > 0.0 { 3.0 * d * d } else { d * d };
    }
    let mut fine_err = 0.0f32;
    for i in 384..432 {
        let d = c_sig[i] - t_sig[i];
        fine_err += if d > 0.0 { 4.0 * d * d } else { d * d };
    }
    let mut env_err = 0.0f32;
    for i in 432..436 {
        let ed = (c_sig[i] / t_sig[i].max(0.01)).ln();
        env_err += ed * ed;
    }
    let vib_d = c_sig[436] - t_sig[436];
    let rate_d = if t_sig[436] >= 0.08 && c_sig[436] >= 0.08 {
        c_sig[437] - t_sig[437]
    } else {
        0.0
    };
    let vib_err = vib_d * vib_d * 1.2 + rate_d * rate_d * 0.6;
    let att_d50 = c_sig[438] - t_sig[438];
    let att_d90 = c_sig[439] - t_sig[439];
    let att_err = att_d50 * att_d50 + att_d90 * att_d90;
    let mut harm_err = 0.0f32;
    for i in 440..444 {
        let hd = c_sig[i] - t_sig[i];
        harm_err += hd * hd;
    }
    (erb_err / 384.0) * 10.0
        + (fine_err / 48.0) * 8.0
        + env_err * 0.5
        + vib_err
        + att_err * 1.0
        + (harm_err / 4.0) * 2.5
}

fn mutate_discover_winner(
    rng: &mut SmallRng,
    base_g: &SidGenome,
    base_f: &FilterSpec,
    is_6581: bool,
    multispeed: i32,
    mut_idx: usize,
) -> (SidGenome, FilterSpec) {
    let mut g = *base_g;
    let mut f = *base_f;
    let mut axes: [u8; 5] = [2, 0, 0, 0, 0];
    let mut n_axes = 1usize; // axis 2: ad/sr attack/sustain ±1
    if f.filt_enabled != 0 {
        axes[n_axes] = 0; // filt_cutoff ±12
        n_axes += 1;
        axes[n_axes] = 1; // filt_res ±2 (preserving upper keytrack nibble)
        n_axes += 1;
    }
    if g.has_vib != 0 {
        axes[n_axes] = 3; // scaled vibrato
        n_axes += 1;
    }
    if genome_has_mod_bits(&g) {
        axes[n_axes] = 4; // dynamic RM/Sync ratio sweep
        n_axes += 1;
    }
    let axis = axes[(mut_idx + rng.random_range(0..n_axes)) % n_axes];
    match axis {
        0 => {
            let cut_floor: i32 = if is_6581 { 0x34 } else { 0x04 };
            let mut dc = rng.random_range(-12i32..=12i32);
            if dc == 0 {
                dc = if rng.random_bool(0.5) { 4 } else { -4 };
            }
            f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(cut_floor, 0xFF) as u8;
            if f.filt_env_ticks > 0 && f.filt_env_step != 0 {
                f.filt_env_start = ((f.filt_env_start as i32) + dc).clamp(cut_floor, 0xFF) as u8;
            }
        }
        1 => {
            let kt_nibble = f.filt_res & 0xF0;
            let res_low = (f.filt_res & 0x0F) as i32;
            let dr = [-2i32, -1, 1, 2][rng.random_range(0..4)];
            f.filt_res = kt_nibble | ((res_low + dr).clamp(0, 15) as u8);
        }
        2 => {
            if rng.random_bool(0.5) {
                let att = ((g.ad >> 4) & 0x0F) as i32;
                let da = if rng.random_bool(0.5) { 1 } else { -1 };
                g.ad = (((att + da).clamp(0, 15) as u8) << 4) | (g.ad & 0x0F);
            } else {
                let sus = ((g.sr >> 4) & 0x0F) as i32;
                let ds = if rng.random_bool(0.5) { 1 } else { -1 };
                g.sr = (((sus + ds).clamp(0, 15) as u8) << 4) | (g.sr & 0x0F);
            }
            if (g.ad >> 4) >= 4 {
                g.firstwave = 0xFF;
            }
            enforce_nohr_noise_invariant(&mut g, multispeed);
            clamp_cmd_setsr_invariant(&mut g);
        }
        4 => {
            if g.mod_sweep_ticks > 0 && g.mod_ratio_end > 0.01 && rng.random_bool(0.20) {
                g.mod_ratio_end = 0.0;
                g.mod_sweep_ticks = 0;
            } else if g.mod_sweep_ticks > 0 && g.mod_ratio_end > 0.01 {
                let end_mult = rng.random_range(0.80f32..=1.25f32);
                g.mod_ratio_end = (g.mod_ratio_end * end_mult).clamp(0.35, 10.0);
                let ms_scale = if multispeed == 0 { 0.5f64 } else { multispeed.max(1) as f64 };
                let dt = (rng.random_range(-4i32..=4i32) as f64 * ms_scale).round() as i32;
                g.mod_sweep_ticks = ((g.mod_sweep_ticks as i32) + dt).clamp(2, 64) as u8;
            } else {
                sample_mod_sweep(rng, &mut g, 6.0, multispeed);
            }
        }
        _ => {
            let ms_scale = multispeed.max(1);
            if rng.random_bool(0.35) {
                let max_vd = (60 * ms_scale).min(220);
                let dd = if rng.random_bool(0.5) { 2 } else { -2 } * ms_scale;
                g.vibdelay = ((g.vibdelay as i32) + dd).clamp(1, max_vd) as u8;
            } else {
                let (vc, vs) = super::eval::perturb_physical_vibrato(rng, g.vib_cmp, g.vib_shift, multispeed);
                g.vib_cmp = vc;
                g.vib_shift = vs;
            }
        }
    }
    (g, f)
}

#[inline]
fn make_discover_hit(ti: usize, score: f32, g: SidGenome, f: FilterSpec) -> DiscoverHit {
    let is_rm = (0..(g.wt_len as usize).min(16))
        .any(|r| (0x10..0xF0).contains(&g.wt_wave[r]) && (g.wt_wave[r] & 0x06) != 0) as u8;
    DiscoverHit {
        target_idx: ti as u32,
        score,
        patch_hash: hash_patch_64(&g, &f),
        genome: g,
        filter: f,
        is_ringmod_or_sync: is_rm,
    }
}

#[derive(Clone, Copy, Debug)]
pub struct DiscoverBatchConfig {
    pub seed_base: u64,
    pub batch_count: usize,
    pub anchor_pitch: i32,
    pub is_drum: bool,
    pub gate_sec: f64,
    pub total_sec: f64,
    pub sr: u32,
    pub is_6581: bool,
    pub multispeed: i32,
}

#[derive(Clone, Copy, Debug)]
pub struct DiscoverTargets<'a> {
    pub sigs_444: &'a [f32],
    pub num_targets: usize,
    pub score_threshold: f32,
    pub max_hits: usize,
}

pub fn discover_score_batch(
    cfg: DiscoverBatchConfig,
    targets: DiscoverTargets<'_>,
) -> Vec<DiscoverHit> {
    let DiscoverBatchConfig {
        seed_base,
        batch_count,
        anchor_pitch,
        gate_sec,
        total_sec,
        sr,
        is_6581,
        multispeed,
        ..
    } = cfg;
    let DiscoverTargets {
        sigs_444: target_sigs_444,
        num_targets,
        score_threshold,
        max_hits,
    } = targets;
    if batch_count == 0 || num_targets == 0 || max_hits == 0 || target_sigs_444.len() < num_targets * 444 {
        return Vec::new();
    }
    let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
    let gate_sec = gate_sec.clamp(0.05, 4.0);
    let total_sec = total_sec.clamp(gate_sec + 0.12, gate_sec + 0.45);
    let n_frames = ((total_sec * renderer.eff_fps).round() as usize).max(6);
    let spf = ((sr as f64 / renderer.eff_fps).round() as usize).max(16);
    let n_out = n_frames * spf;
    let f_anchor_hz = 440.0f32 * 2.0f32.powf((anchor_pitch as f32 - 69.0) / 12.0);

    let mut rng = SmallRng::seed_from_u64(seed_base ^ ((anchor_pitch as u64) << 12));
    let mut patches = Vec::with_capacity(batch_count);
    for k in 0..batch_count {
        // Emphasize role 3 (RingMod/Sync) & role 2 (multi-row transient) for exotic discovery
        let role = match k % 5 {
            0 => 0,
            1 => 1,
            2 => 2,
            _ => 3,
        };
        patches.push(sample_pool_patch(
            &mut rng,
            role,
            f_anchor_hz,
            is_6581,
            multispeed,
            gate_sec as f32,
        ));
    }

    let Some(feats) = render_discover_features(
        &patches,
        anchor_pitch,
        gate_sec,
        total_sec,
        sr,
        is_6581,
        &renderer,
        n_frames,
        spf,
        n_out,
    ) else {
        return Vec::new();
    };

    let cand_sigs: Vec<[f32; 444]> = feats.iter().map(pack_erb_sig444).collect();
    let mut per_target: Vec<Vec<(f32, usize)>> = (0..num_targets)
        .into_par_iter()
        .map(|ti| {
            let t_sig = &target_sigs_444[ti * 444..(ti + 1) * 444];
            let mut hits = Vec::new();
            for (ci, c_sig) in cand_sigs.iter().enumerate().take(batch_count) {
                let score = score_discover_sig(c_sig, t_sig);
                if score < score_threshold {
                    hits.push((score, ci));
                }
            }
            hits.sort_by(|a, b| a.0.total_cmp(&b.0));
            hits.truncate(4);
            hits
        })
        .collect();

    // Local evolutionary refinement on up to 32 unique top-scoring (genome, filter) winners.
    let mut winner_pool: Vec<(f32, usize)> = per_target
        .iter()
        .flat_map(|list| list.iter().copied())
        .collect();
    winner_pool.sort_by(|a, b| a.0.total_cmp(&b.0));
    let mut seen_hashes: HashSet<u64> = HashSet::with_capacity(96);
    let mut winners: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(32);
    for &(_, ci) in &winner_pool {
        let (g, f) = patches[ci];
        let h = hash_patch_64(&g, &f);
        if seen_hashes.insert(h) {
            winners.push((g, f));
            if winners.len() >= 32 {
                break;
            }
        }
    }

    let mut refined_patches: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(winners.len() * 2);
    for (wg, wf) in &winners {
        for m_idx in 0..2usize {
            let (mg, mf) = mutate_discover_winner(&mut rng, wg, wf, is_6581, multispeed, m_idx);
            let mh = hash_patch_64(&mg, &mf);
            if seen_hashes.insert(mh) {
                refined_patches.push((mg, mf));
            }
        }
    }

    let mut per_target_hits: Vec<Vec<DiscoverHit>> = per_target
        .drain(..)
        .enumerate()
        .map(|(ti, list)| {
            list.into_iter()
                .map(|(score, ci)| make_discover_hit(ti, score, patches[ci].0, patches[ci].1))
                .collect()
        })
        .collect();

    if !refined_patches.is_empty() {
        if let Some(ref_feats) = render_discover_features(
            &refined_patches,
            anchor_pitch,
            gate_sec,
            total_sec,
            sr,
            is_6581,
            &renderer,
            n_frames,
            spf,
            n_out,
        ) {
            let ref_sigs: Vec<[f32; 444]> = ref_feats.iter().map(pack_erb_sig444).collect();
            let refined_per_target: Vec<Vec<(f32, usize)>> = (0..num_targets)
                .into_par_iter()
                .map(|ti| {
                    let t_sig = &target_sigs_444[ti * 444..(ti + 1) * 444];
                    let mut hits = Vec::new();
                    for (ri, r_sig) in ref_sigs.iter().enumerate() {
                        let score = score_discover_sig(r_sig, t_sig);
                        if score < score_threshold {
                            hits.push((score, ri));
                        }
                    }
                    hits.sort_by(|a, b| a.0.total_cmp(&b.0));
                    hits.truncate(4);
                    hits
                })
                .collect();

            for (ti, ref_list) in refined_per_target.into_iter().enumerate() {
                if ref_list.is_empty() {
                    continue;
                }
                let tgt_hits = &mut per_target_hits[ti];
                for (score, ri) in ref_list {
                    let (g, f) = refined_patches[ri];
                    let hit = make_discover_hit(ti, score, g, f);
                    if let Some(existing) = tgt_hits.iter_mut().find(|h| h.patch_hash == hit.patch_hash) {
                        if hit.score < existing.score {
                            *existing = hit;
                        }
                    } else {
                        tgt_hits.push(hit);
                    }
                }
                tgt_hits.sort_by(|a, b| a.score.total_cmp(&b.score));
                tgt_hits.truncate(4);
            }
        }
    }

    let mut all_hits: Vec<DiscoverHit> = per_target_hits.into_iter().flatten().collect();
    all_hits.sort_by(|a, b| a.score.total_cmp(&b.score));
    all_hits.truncate(max_hits);
    all_hits
}

fn sample_drum_pool_patch(
    rng: &mut SmallRng,
    archetype: usize,
    is_6581: bool,
    multispeed: i32,
) -> (SidGenome, FilterSpec) {
    if rng.random_bool(0.08) {
        return sample_wildcard_patch(rng, true, 130.81, multispeed);
    }
    let mut g = SidGenome::default();
    let mut f = FilterSpec::default();
    let att = 0u8;
    let dec = rng.random_range(1u8..=8u8);
    let sus = rng.random_range(0u8..=4u8);
    let rel = if archetype == 2 || archetype == 3 {
        rng.random_range(1u8..=12u8)
    } else {
        rng.random_range(1u8..=7u8)
    };
    g.ad = (att << 4) | dec;
    g.sr = (sus << 4) | rel;
    g.pt_init = rng.random_range(0x0180u16..=0x0D00u16);
    g.wt_loop = -1;
    let ms_scale = multispeed.max(1) as u8;

    match archetype {
        0 => {
            // Kick / Tom: fast downward pitch-drop over 3-4 rows
            let body_w = [0x11u8, 0x41, 0x31][rng.random_range(0..3)];
            let top_note = rng.random_range(54u8..=78u8);
            let mid_note = top_note.saturating_sub(rng.random_range(8u8..=16u8));
            let bot_note = mid_note.saturating_sub(rng.random_range(6u8..=14u8)).max(28);
            g.wt_len = 4;
            g.wt_wave[0] = if rng.random_bool(0.6) { 0x81 } else { body_w };
            g.wt_note[0] = if g.wt_wave[0] == 0x81 { rng.random_range(0xA0..=0xD0) } else { 0x80 + top_note };
            g.wt_wave[1] = body_w;
            g.wt_note[1] = 0x80 + top_note;
            g.wt_wave[2] = body_w;
            g.wt_note[2] = 0x80 + mid_note;
            g.wt_wave[3] = body_w;
            g.wt_note[3] = 0x80 + bot_note;
            if rng.random_bool(0.55) {
                f.filt_enabled = 1;
                f.filt_mode = 0x90; // LP
                f.filt_cutoff = cutoff_hz_to_reg(rng.random_range(140.0f32..1400.0), is_6581);
                f.filt_res = rng.random_range(2..=12);
                f.filt_voice_mask = 0x01;
            }
        }
        1 => {
            // Snare / Clap: noise burst -> pitched body -> noise tail
            let body_w = [0x11u8, 0x41, 0x21][rng.random_range(0..3)];
            let body_note = rng.random_range(40u8..=60u8);
            g.wt_len = 3;
            g.wt_wave[0] = 0x81;
            g.wt_note[0] = rng.random_range(0xA4..=0xDC);
            g.wt_wave[1] = body_w;
            g.wt_note[1] = 0x80 + body_note;
            g.wt_wave[2] = 0x81;
            g.wt_note[2] = rng.random_range(0x98..=0xD4);
            if rng.random_bool(0.7) {
                f.filt_enabled = 1;
                f.filt_mode = [0xA0u8, 0xC0, 0x90][rng.random_range(0..3)];
                f.filt_cutoff = cutoff_hz_to_reg(rng.random_range(400.0f32..6000.0), is_6581);
                f.filt_res = rng.random_range(0..=12);
                f.filt_voice_mask = 0x01;
            }
        }
        2 => {
            // Hi-Hat / Cymbal / Shaker: high-rate LFSR noise + HP/BP filter
            g.wt_len = 2;
            g.wt_wave[0] = 0x81;
            g.wt_note[0] = rng.random_range(0xB8..=0xDF);
            g.wt_wave[1] = 0x81;
            g.wt_note[1] = rng.random_range(0xB0..=0xDF);
            f.filt_enabled = 1;
            f.filt_mode = if rng.random_bool(0.6) { 0xC0 } else { 0xA0 };
            f.filt_cutoff = cutoff_hz_to_reg(rng.random_range(2200.0f32..10500.0), is_6581);
            f.filt_res = rng.random_range(0..=12);
            f.filt_voice_mask = 0x01;
        }
        3 => {
            // Metallic / Bell / Rim / Cowbell / Triangle / Ride Bell / Agogo: RingMod or Sync (incl. 3-6 kHz)
            const RATIOS: [f32; 8] = [std::f32::consts::FRAC_1_SQRT_2, 1.0, std::f32::consts::SQRT_2, 1.5, 2.13, 2.8284, std::f32::consts::PI, 4.17];
            g.ring_mod_ratio = RATIOS[rng.random_range(0..RATIOS.len())] * rng.random_range(0.95f32..1.05f32);
            let rm_w = [0x15u8, 0x55, 0x75, 0x43][rng.random_range(0..4)];
            let note = rng.random_range(44u8..=95u8);
            g.wt_len = 2;
            g.wt_wave[0] = if rng.random_bool(0.4) { 0x81 } else { rm_w };
            g.wt_note[0] = if g.wt_wave[0] == 0x81 { rng.random_range(0xB0..=0xDF) } else { 0x80 + note };
            g.wt_wave[1] = rm_w;
            g.wt_note[1] = 0x80 + note;
            if rng.random_bool(0.65) {
                f.filt_enabled = 1;
                f.filt_mode = [0xA0u8, 0xC0, 0x90, 0xB0][rng.random_range(0..4)];
                f.filt_cutoff = cutoff_hz_to_reg(rng.random_range(600.0f32..8000.0), is_6581);
                f.filt_res = rng.random_range(0..=13);
                f.filt_voice_mask = 0x01;
            }
        }
        4 => {
            // Multi-Burst / Ratchet (Hand Clap, Vibraslap, Short/Long Guiro, Tambourine):
            // 3-5 schnelle Noise-Bursts (0x81 <-> Gate-Drop 0x80 oder 0xF6 SETSR-Retrigger) + BP/HP-Filter
            let n_bursts = rng.random_range(3usize..=5usize);
            let use_setsr = rng.random_bool(0.40);
            let base_nf = rng.random_range(0xA4u8..=0xDFu8);
            let mut row = 0usize;
            for b in 0..n_bursts {
                if row >= 16 {
                    break;
                }
                let nf = (base_nf as i32 + rng.random_range(-6i32..=6i32)).clamp(0x98, 0xDF) as u8;
                g.wt_wave[row] = 0x81;
                g.wt_note[row] = nf;
                row += 1;
                if b + 1 < n_bursts {
                    let rem_after = n_bursts - b - 1;
                    // Reserve at least 2 rows per remaining burst (0x81 + gap) except final burst (1 row)
                    let min_tail_rows = rem_after * 2 - 1;
                    if row + 1 + min_tail_rows < 16 && rng.random_bool(0.45) {
                        let d_on = (rng.random_range(1u8..=2u8) * ms_scale).clamp(1, 0x0F);
                        g.wt_wave[row] = d_on;
                        g.wt_note[row] = 0x80;
                        row += 1;
                    }
                    if row + min_tail_rows < 16 {
                        g.wt_wave[row] = 0x80;
                        g.wt_note[row] = 0x80;
                        row += 1;
                    }
                    if use_setsr && row + min_tail_rows < 16 {
                        let sr_burst = (rng.random_range(0u8..=3u8) << 4) | rng.random_range(3u8..=7u8);
                        g.wt_wave[row] = 0xF6;
                        g.wt_note[row] = sr_burst;
                        row += 1;
                    }
                    if row + min_tail_rows < 16 && rng.random_bool(0.75) {
                        let d_off = (rng.random_range(1u8..=3u8) * ms_scale).clamp(1, 0x0F);
                        g.wt_wave[row] = d_off;
                        g.wt_note[row] = 0x80;
                        row += 1;
                    }
                }
            }
            g.wt_len = (row as u8).clamp(1, 16);
            f.filt_enabled = 1;
            f.filt_mode = if rng.random_bool(0.55) { 0xA0 } else { 0xC0 };
            f.filt_cutoff = cutoff_hz_to_reg(rng.random_range(900.0f32..7500.0), is_6581);
            f.filt_res = rng.random_range(2..=12);
            f.filt_voice_mask = 0x01;
        }
        _ => {
            // High-Whistle & Pitch-Bend Drum (Short Whistle, Mute/Open Cuica, Conga)
            let w = if rng.random_bool(0.55) { 0x11u8 } else { 0x41u8 };
            let note = rng.random_range(68u8..=95u8);
            g.wt_wave[0] = w;
            g.wt_note[0] = 0x80 + note;
            if rng.random_bool(0.65) {
                g.wt_wave[1] = if rng.random_bool(0.5) { 0xF1 } else { 0xF2 };
                g.wt_note[1] = rng.random_range(12u8..=64u8);
                if rng.random_bool(0.45) {
                    let d_ticks = (rng.random_range(2u8..=6u8) * ms_scale).clamp(1, 0x0F);
                    g.wt_wave[2] = d_ticks;
                    g.wt_note[2] = 0x80;
                    g.wt_wave[3] = 0xF1;
                    g.wt_note[3] = 0x00;
                    g.wt_len = 4;
                } else {
                    g.wt_len = 2;
                }
            } else {
                g.wt_len = 1;
                if rng.random_bool(0.70) {
                    g.has_vib = 1;
                    g.vibdelay = rng.random_range(0u8..=4u8) * ms_scale.min(4);
                    let (vc, vs) = sample_physical_vib_params(rng, multispeed, 2.5, 8.0, 8.0, 50.0);
                    g.vib_cmp = vc;
                    g.vib_shift = vs;
                }
            }
            if rng.random_bool(0.40) {
                f.filt_enabled = 1;
                f.filt_mode = if rng.random_bool(0.6) { 0x90 } else { 0xA0 };
                f.filt_cutoff = cutoff_hz_to_reg(rng.random_range(1500.0f32..9000.0), is_6581);
                f.filt_res = rng.random_range(0..=10);
                f.filt_voice_mask = 0x01;
            }
        }
    }
    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, multispeed);
    (g, f)
}

pub fn discover_drum_score_batch(
    cfg: DiscoverBatchConfig,
    targets: DiscoverTargets<'_>,
) -> Vec<DiscoverHit> {
    let DiscoverBatchConfig {
        seed_base,
        batch_count,
        sr,
        is_6581,
        multispeed,
        ..
    } = cfg;
    let DiscoverTargets {
        sigs_444: target_sigs_444,
        num_targets,
        score_threshold,
        max_hits,
    } = targets;
    if batch_count == 0 || num_targets == 0 || max_hits == 0 || target_sigs_444.len() < num_targets * 444 {
        return Vec::new();
    }
    let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
    let anchor_pitch = 48i32;
    let gate_sec = 0.14;
    let total_sec = 0.32;
    let n_frames = ((total_sec * renderer.eff_fps).round() as usize).max(6);
    let spf = ((sr as f64 / renderer.eff_fps).round() as usize).max(16);
    let n_out = n_frames * spf;

    let mut rng = SmallRng::seed_from_u64(seed_base ^ 0xD400_5555_u64);
    let mut patches = Vec::with_capacity(batch_count);
    for k in 0..batch_count {
        patches.push(sample_drum_pool_patch(&mut rng, k % 6, is_6581, multispeed));
    }

    let feats: Vec<AudioFeatures> = if let Some(cuda) = global_cuda_engine() {
        let pitches = vec![anchor_pitch; batch_count];
        let gates = vec![Some(gate_sec); batch_count];
        let mut jobs = Vec::with_capacity(batch_count);
        for (g, f) in &patches {
            let vf = renderer.build_voice_frames_ex(
                g,
                anchor_pitch,
                gate_sec,
                1.0,
                1,
                true,
                None,
                Some(total_sec),
                0.0,
            );
            let nf = vf.n_frames;
            let voice_bit = 1u8 << (g.role_ch & 0x07);
            let voice_is_filtered = crate::sid_model::filter_is_active_for_voice_bit(f, voice_bit);
            let (frame_cut, frame_res, mut frame_fmode) =
                renderer.compute_filter_frames_raw(if voice_is_filtered { Some(f) } else { None }, nf, anchor_pitch);
            if voice_is_filtered {
                crate::sid_model::normalize_fmode_for_single_voice(&mut frame_fmode, voice_bit);
            }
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
                trim_test_f0: vf.has_test_f0,
                ring_mod_ratio: g.ring_mod_ratio,
            });
        }
        match cuda.render_fused_features_batch(
            &jobs,
            &pitches,
            &gates,
            None,
            crate::cuda_backend::FusedBatchConfig {
                sample_rate: sr,
                is_6581,
                aa_decimation: false,
                n_frames,
                samples_per_frame: spf,
                n_out_samples: n_out,
                peak_norm: true,
            },
        ) {
            Ok(v) => v,
            Err(_) => return Vec::new(),
        }
    } else {
        let sample = NoteSample {
            midi_pitch: anchor_pitch,
            gate_sec: gate_sec as f32,
            velocity_dyn: 1.0,
        };
        patches
            .par_iter()
            .map(|(g, f)| {
                let f_opt = if f.filt_enabled != 0 { Some(f) } else { None };
                let (wav, env_peak, raw_peak) = super::eval::render_cross_sid_mix_exact_with_peak(
                    &[(g, f_opt, 0.0, 15)],
                    &sample,
                    &renderer,
                    false,
                    Some(total_sec),
                );
                compute_audio_features_with_peak(
                    &wav,
                    sr,
                    anchor_pitch,
                    Some(gate_sec),
                    env_peak,
                    Some(raw_peak),
                    RESID_PATCH_FLAG_IS_REF,
                )
            })
            .collect()
    };

    let cand_sigs: Vec<[f32; 444]> = feats.iter().map(pack_erb_sig444).collect();
    let per_target: Vec<Vec<(f32, usize)>> = (0..num_targets)
        .into_par_iter()
        .map(|ti| {
            let t_sig = &target_sigs_444[ti * 444..(ti + 1) * 444];
            let mut hits = Vec::new();
            for (ci, c_sig) in cand_sigs.iter().enumerate().take(batch_count) {
                let mut erb_err = 0.0f32;
                for i in 0..384 {
                    let d = c_sig[i] - t_sig[i];
                    erb_err += if d > 0.0 { 3.0 * d * d } else { d * d };
                }
                let mut env_err = 0.0f32;
                for i in 432..436 {
                    let ed = (c_sig[i] / t_sig[i].max(0.01)).ln();
                    env_err += ed * ed;
                }
                let score = (erb_err / 384.0) * 12.0 + env_err * 0.6;
                if score < score_threshold {
                    hits.push((score, ci));
                }
            }
            hits.sort_by(|a, b| a.0.total_cmp(&b.0));
            hits.truncate(4);
            hits
        })
        .collect();

    let mut all_hits = Vec::new();
    for (ti, list) in per_target.into_iter().enumerate() {
        for (score, ci) in list {
            let (g, f) = patches[ci];
            let is_rm = (0..(g.wt_len as usize).min(16))
                .any(|r| (0x10..0xF0).contains(&g.wt_wave[r]) && (g.wt_wave[r] & 0x06) != 0) as u8;
            all_hits.push(DiscoverHit {
                target_idx: ti as u32,
                score,
                patch_hash: hash_patch_64(&g, &f),
                genome: g,
                filter: f,
                is_ringmod_or_sync: is_rm,
            });
        }
    }
    all_hits.sort_by(|a, b| a.score.total_cmp(&b.score));
    all_hits.truncate(max_hits);
    all_hits
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct DiscoverMultiHit {
    pub target_idx: u32,
    pub voices: u8,
    pub vol2: u8,
    pub vol3: u8,
    pub _pad: u8,
    pub score: f32,
    pub combo_hash: u64,
    pub g1: SidGenome,
    pub f1: FilterSpec,
    pub g2: SidGenome,
    pub f2: FilterSpec,
    pub g3: SidGenome,
    pub f3: FilterSpec,
}

fn sig444_power_384(sig: &[f32]) -> [f32; 384] {
    let mut out = [0.0f32; 384];
    for t in 0..16 {
        let env = if t < 2 {
            sig[432].max(0.02)
        } else if t < 7 {
            sig[433].max(0.02)
        } else if t < 12 {
            sig[434].max(0.02)
        } else {
            sig[435].max(0.01)
        };
        let p_scale = env * env;
        let row = t * 24;
        for b in 0..24 {
            out[row + b] = erb_norm_to_power(sig[row + b]) * p_scale;
        }
    }
    out
}

fn score_mixed_power_against_sig444(
    p_mix: &[f32; 384],
    t_sig: &[f32],
) -> f32 {
    let mut erb_err = 0.0f32;
    let mut env_err = 0.0f32;
    let mut e_sum = [0.0f32; 4];
    for t in 0..16 {
        let row = t * 24;
        let mut row_max = 1e-9f32;
        for b in 0..24 {
            if p_mix[row + b] > row_max {
                row_max = p_mix[row + b];
            }
        }
        let rms_est = row_max.sqrt().max(1e-4);
        if t < 2 {
            e_sum[0] += rms_est * 0.5;
        } else if t < 7 {
            e_sum[1] += rms_est * 0.2;
        } else if t < 12 {
            e_sum[2] += rms_est * 0.2;
        } else {
            e_sum[3] += rms_est * 0.25;
        }
        for b in 0..24 {
            let db_norm = power_ratio_to_erb_norm(p_mix[row + b] / row_max);
            let d = db_norm - t_sig[row + b];
            erb_err += if d > 0.0 { 3.0 * d * d } else { d * d };
        }
    }
    let peak_e = e_sum.iter().copied().fold(1e-4f32, f32::max);
    let inv_peak = 1.0 / peak_e;
    for i in 0..4 {
        let ed = ((e_sum[i] * inv_peak).max(1e-4) / t_sig[432 + i].max(0.01)).ln();
        env_err += ed * ed;
    }
    (erb_err / 384.0) * 10.0 + env_err * 0.5
}

pub fn discover_greenfield_2v3v_batch(
    extra_seeds: &[(SidGenome, FilterSpec)],
    cfg: DiscoverBatchConfig,
    targets: DiscoverTargets<'_>,
) -> Vec<DiscoverMultiHit> {
    let DiscoverBatchConfig {
        anchor_pitch,
        is_drum,
        gate_sec,
        total_sec,
        sr,
        is_6581,
        multispeed,
        ..
    } = cfg;
    let DiscoverTargets {
        sigs_444: target_sigs_444,
        num_targets,
        score_threshold,
        max_hits,
    } = targets;
    if num_targets == 0 || target_sigs_444.len() < num_targets * 444 || max_hits == 0 {
        return Vec::new();
    }
    let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
    let gate_sec = gate_sec.clamp(0.05, 4.0);
    let total_sec = total_sec.clamp(gate_sec + 0.12, gate_sec + 0.45);
    let Some((pool, base_len)) = build_pool_with_extra(&renderer, multispeed, anchor_pitch, gate_sec, total_sec, is_drum, extra_seeds) else {
        return Vec::new();
    };
    let n_pool = pool.patches.len();
    if n_pool < 3 {
        return Vec::new();
    }

    let per_target: Vec<Vec<DiscoverMultiHit>> = (0..num_targets)
        .into_par_iter()
        .map(|ti| {
            let t_sig = &target_sigs_444[ti * 444..(ti + 1) * 444];
            let t_pow = sig444_power_384(t_sig);
            let max_t = t_pow.iter().copied().fold(1e-6f32, f32::max);
            let eps = 0.03 * max_t;
            let mut gamma = [0.0f32; 384];
            let mut t_tilde = [0.0f32; 384];
            for b in 0..384 {
                gamma[b] = (t_pow[b] + eps).powf(-0.85);
                t_tilde[b] = gamma[b] * t_pow[b];
            }

            let k_idx = select_diverse_k_with_extra(&pool, &t_sig[0..384], &t_pow, &gamma, 8, base_len);
            let top_pairs = rank_all_pairs(&pool, &k_idx, &t_sig[0..384], &t_pow, &gamma);
            let mut out = Vec::new();

            // Best 2V pairs (Option B)
            for &(_, idx1, idx2, v1, v2) in top_pairs.iter().take(2) {
                let (i1, i2, vol2) = if v1 >= v2 {
                    (idx1, idx2, v2)
                } else {
                    (idx2, idx1, v1)
                };
                let a2 = (vol2 as f32 / 15.0).powi(2);
                let mut p_mix = [0.0f32; 384];
                for b in 0..384 {
                    p_mix[b] = pool.pow_384[i1][b] + a2 * pool.pow_384[i2][b];
                }
                let score = score_mixed_power_against_sig444(&p_mix, t_sig);
                if score < score_threshold {
                    let (g1, f1) = pool.patches[i1];
                    let (g2, f2) = pool.patches[i2];
                    let h = hash_patch_64(&g1, &f1) ^ hash_patch_64(&g2, &f2).rotate_left(17) ^ ((vol2 as u64) << 56);
                    out.push(DiscoverMultiHit {
                        target_idx: ti as u32,
                        voices: 2,
                        vol2,
                        vol3: 0,
                        _pad: 0,
                        score,
                        combo_hash: h,
                        g1,
                        f1,
                        g2,
                        f2,
                        g3: SidGenome::default(),
                        f3: FilterSpec::default(),
                    });
                }
            }

            // Best 3V beam (Option C): top 8 2V pairs x k_idx
            let mut best_3v: Option<(f32, usize, usize, usize, u8, u8)> = None;
            for &(_, idx1, idx2, v1, v2) in top_pairs.iter().take(8) {
                let (i1, i2, vol2) = if v1 >= v2 {
                    (idx1, idx2, v2)
                } else {
                    (idx2, idx1, v1)
                };
                let a2 = (vol2 as f32 / 15.0).powi(2);
                let mut p_mix2 = [0.0f32; 384];
                let mut r_tilde = [0.0f32; 384];
                for b in 0..384 {
                    let pm = pool.pow_384[i1][b] + a2 * pool.pow_384[i2][b];
                    p_mix2[b] = pm;
                    r_tilde[b] = (t_tilde[b] - gamma[b] * pm).max(0.0);
                }
                for &i3 in &k_idx {
                    if i3 == i1 || i3 == i2 {
                        continue;
                    }
                    let p3 = &pool.pow_384[i3];
                    let mut num = 0.0f32;
                    let mut den = 1e-12f32;
                    for b in 0..384 {
                        let gp3 = gamma[b] * p3[b];
                        num += gp3 * r_tilde[b];
                        den += gp3 * gp3;
                    }
                    let w3 = (num / den).clamp(0.0, 1.0);
                    let vol3 = ((15.0 * w3.sqrt()).round() as i32).clamp(2, 15) as u8;
                    let a3 = (vol3 as f32 / 15.0).powi(2);
                    let mut p_mix3 = [0.0f32; 384];
                    for b in 0..384 {
                        p_mix3[b] = p_mix2[b] + a3 * p3[b];
                    }
                    let score3 = score_mixed_power_against_sig444(&p_mix3, t_sig);
                    if best_3v.is_none_or(|b| score3 < b.0) {
                        best_3v = Some((score3, i1, i2, i3, vol2, vol3));
                    }
                }
            }
            if let Some((score3, i1, i2, i3, vol2, vol3)) = best_3v {
                if score3 < score_threshold {
                    let (g1, f1) = pool.patches[i1];
                    let (g2, f2) = pool.patches[i2];
                    let (g3, f3) = pool.patches[i3];
                    let h = hash_patch_64(&g1, &f1)
                        ^ hash_patch_64(&g2, &f2).rotate_left(17)
                        ^ hash_patch_64(&g3, &f3).rotate_left(35)
                        ^ ((vol2 as u64) << 56)
                        ^ ((vol3 as u64) << 48);
                    out.push(DiscoverMultiHit {
                        target_idx: ti as u32,
                        voices: 3,
                        vol2,
                        vol3,
                        _pad: 0,
                        score: score3,
                        combo_hash: h,
                        g1,
                        f1,
                        g2,
                        f2,
                        g3,
                        f3,
                    });
                }
            }
            out
        })
        .collect();

    let mut all_hits: Vec<DiscoverMultiHit> = per_target.into_iter().flatten().collect();
    all_hits.sort_by(|a, b| a.score.total_cmp(&b.score));
    all_hits.truncate(max_hits);
    all_hits
}

#[cfg(test)]
mod mod_sweep_tests {
    use super::*;

    #[test]
    fn mod_sweep_hash_and_render_distinguish_static_vs_swept_ringmod() {
        let mut g_static = SidGenome {
            ad: 0x08,
            sr: 0x66,
            firstwave: 0x09,
            wt_len: 1,
            wt_loop: -1,
            ring_mod_ratio: 2.0,
            mod_ratio_end: 0.0,
            mod_sweep_ticks: 0,
            ..Default::default()
        };
        g_static.wt_wave[0] = 0x15; // Triangle + RingMod
        let mut g_swept = g_static;
        g_swept.mod_ratio_end = 0.75;
        g_swept.mod_sweep_ticks = 10;

        let f = FilterSpec::default();
        assert!(!has_active_mod_sweep(&g_static));
        assert!(has_active_mod_sweep(&g_swept));
        assert_ne!(hash_patch_64(&g_static, &f), hash_patch_64(&g_swept, &f));

        // Non-RM/Sync patches must never trigger CPU sweep routing
        let mut g_tri = g_swept;
        g_tri.wt_wave[0] = 0x11;
        assert!(!has_active_mod_sweep(&g_tri));

        let sr = 24000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let gate_sec = 0.25;
        let total_sec = 0.40;
        let n_frames = ((total_sec * renderer.eff_fps).round() as usize).max(6);
        let spf = renderer.samples_per_frame;
        let n_out = n_frames * spf;
        let feats = render_discover_features(
            &[(g_static, f), (g_swept, f)],
            60,
            gate_sec,
            total_sec,
            sr,
            false,
            &renderer,
            n_frames,
            spf,
            n_out,
        )
        .expect("render_discover_features must succeed");
        assert_eq!(feats.len(), 2);
        let sig0 = pack_erb_sig444(&feats[0]);
        let sig1 = pack_erb_sig444(&feats[1]);
        let max_erb_diff = sig0[..384]
            .iter()
            .zip(sig1[..384].iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);
        assert!(
            max_erb_diff > 0.02,
            "swept RingMod must render differently from static RingMod (max_erb_diff={max_erb_diff})"
        );
    }
}
