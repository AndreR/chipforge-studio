use once_cell::sync::Lazy;
use rustysynth::{SoundFont, Synthesizer, SynthesizerSettings};
use std::collections::HashMap;
use std::f32::consts::TAU;
use std::fs::File;
use std::path::Path;
use std::sync::{Arc, Mutex};

static SF2_CACHE: Lazy<Mutex<HashMap<String, Arc<SoundFont>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

const MAX_PROBE_SEC: f32 = 600.0;

pub(crate) fn sanitize_probe_durations(gate_sec: f32, total_sec: f32, sr: u32) -> (usize, usize) {
    let safe_gate = if gate_sec.is_finite() {
        gate_sec.clamp(0.01, MAX_PROBE_SEC)
    } else {
        0.01
    };
    let safe_total = if total_sec.is_finite() {
        total_sec.clamp(0.05, MAX_PROBE_SEC).max(safe_gate)
    } else {
        safe_gate.max(0.05)
    };
    let total_samples = (safe_total * sr as f32).round() as usize;
    let gate_samples = ((safe_gate * sr as f32).round() as usize).min(total_samples);
    (total_samples, gate_samples)
}

/// Loads and caches a SoundFont2 file by canonical path so each `.sf2` is parsed only once.
pub fn load_soundfont_cached(sf2_path: &str) -> Result<Arc<SoundFont>, String> {
    let trimmed = sf2_path.trim();
    if trimmed.is_empty() {
        return Err("Empty SoundFont path".to_string());
    }
    let canonical = std::fs::canonicalize(Path::new(trimmed))
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_else(|_| trimmed.to_string());

    {
        let cache = SF2_CACHE
            .lock()
            .map_err(|_| "SF2 cache mutex poisoned".to_string())?;
        if let Some(sf2) = cache.get(&canonical) {
            return Ok(Arc::clone(sf2));
        }
    }

    let mut file = File::open(&canonical)
        .map_err(|e| format!("Failed to open SoundFont '{}': {}", canonical, e))?;
    let sf2 = Arc::new(
        SoundFont::new(&mut file)
            .map_err(|e| format!("Failed to parse SoundFont '{}': {}", canonical, e))?,
    );

    let mut cache = SF2_CACHE
        .lock()
        .map_err(|_| "SF2 cache mutex poisoned".to_string())?;
    let entry = cache.entry(canonical).or_insert_with(|| Arc::clone(&sf2));
    Ok(Arc::clone(entry))
}

/// Renders a single probe note (or layered programs) using `rustysynth` with default MIDI velocity
/// (96 melodic / 100 percussion).
pub fn render_sf2_probe(
    sf2_path: &str,
    progs: &[i32],
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: bool,
) -> Result<Vec<f32>, String> {
    let default_vel = if is_perc { 100 } else { 96 };
    render_sf2_probe_with_vel(
        sf2_path,
        progs,
        midi_pitch,
        gate_sec,
        total_sec,
        sample_rate,
        is_perc,
        default_vel,
    )
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct Sf2MixLayer {
    pub bank: i32,
    pub prog: i32,
    pub gain: f32,
    pub transpose: i32,
}

fn sanitize_mix_layer(layer: &Sf2MixLayer, base_pitch: i32) -> (i32, i32, f32, i32) {
    let bank = layer.bank.clamp(0, 128);
    let prog = layer.prog.clamp(0, 127);
    let gain = if layer.gain.is_finite() {
        layer.gain.max(0.0)
    } else {
        0.0
    };
    let pitch = base_pitch.saturating_add(layer.transpose).clamp(0, 127);
    (bank, prog, gain, pitch)
}

fn peak_normalize_mono(mono: &mut [f32], target_peak: f32) {
    let mut peak = 0.0f32;
    for &m in mono.iter() {
        let a = m.abs();
        if a > peak {
            peak = a;
        }
    }
    if peak > 1e-5 {
        let scale = target_peak / peak;
        for s in mono {
            *s *= scale;
        }
    }
}

/// Renders a single probe note (or layered programs) using `rustysynth` with explicit MIDI velocity (`1..=127`).
#[allow(clippy::too_many_arguments)]
pub fn render_sf2_probe_with_vel(
    sf2_path: &str,
    progs: &[i32],
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: bool,
    velocity: u8,
) -> Result<Vec<f32>, String> {
    let sf2 = load_soundfont_cached(sf2_path)?;
    let sr = sample_rate.max(8000);
    let mut settings = SynthesizerSettings::new(sr as i32);
    settings.enable_reverb_and_chorus = false;

    let mut synth = Synthesizer::new(&sf2, &settings)
        .map_err(|e| format!("Failed to create rustysynth Synthesizer: {}", e))?;

    let (total_samples, gate_samples) = sanitize_probe_durations(gate_sec, total_sec, sr);
    let tail_samples = total_samples.saturating_sub(gate_samples);

    let pitch = midi_pitch.clamp(0, 127);
    let vel = velocity.clamp(1, 127) as i32;
    let mut active_channels: Vec<i32> = Vec::new();

    if is_perc {
        synth.note_on(9, pitch, vel);
        active_channels.push(9);
    } else if progs.is_empty() {
        synth.process_midi_message(0, 0xC0, 0, 0);
        synth.note_on(0, pitch, vel);
        active_channels.push(0);
    } else {
        for (idx, &prog) in progs.iter().enumerate() {
            let ch = if idx >= 9 { idx + 1 } else { idx };
            if ch >= 16 {
                break;
            }
            let ch_i32 = ch as i32;
            let p_clamped = prog.clamp(0, 127);
            synth.process_midi_message(ch_i32, 0xC0, p_clamped, 0);
            synth.note_on(ch_i32, pitch, vel);
            active_channels.push(ch_i32);
        }
    }

    let mut left = vec![0.0f32; total_samples];
    let mut right = vec![0.0f32; total_samples];

    if gate_samples > 0 {
        synth.render(&mut left[..gate_samples], &mut right[..gate_samples]);
    }

    for &ch in &active_channels {
        synth.note_off(ch, pitch);
    }

    if tail_samples > 0 {
        synth.render(&mut left[gate_samples..], &mut right[gate_samples..]);
    }

    let mut mono = vec![0.0f32; total_samples];
    for i in 0..total_samples {
        mono[i] = 0.5 * (left[i] + right[i]);
    }

    // Peak-normalize non-silent SF2 probe renders (`peak > 1e-5`) to 0.85 so quiet presets
    // (e.g. MuseScore Piano ~ -51 dB) stay well above loss floors and match A/B WAV loudness.
    peak_normalize_mono(&mut mono, 0.85);

    Ok(mono)
}

/// Renders a multi-layer SF2 combo probe by synthesizing each `Sf2MixLayer` on an isolated
/// `Synthesizer` instance (avoiding channel/bank collisions across >16 layers or drum channel 9),
/// scaling each mono mix by `layer.gain.max(0.0)`, summing, and peak-normalizing to `0.85`.
#[allow(clippy::too_many_arguments)]
pub fn render_sf2_combo_probe(
    sf2_path: &str,
    layers: &[Sf2MixLayer],
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    velocity: u8,
) -> Result<Vec<f32>, String> {
    let sf2 = load_soundfont_cached(sf2_path)?;
    if layers.is_empty() {
        return render_sf2_probe_with_vel(
            sf2_path,
            &[0],
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            false,
            velocity,
        );
    }

    let sr = sample_rate.max(8000);
    let mut settings = SynthesizerSettings::new(sr as i32);
    settings.enable_reverb_and_chorus = false;

    let (total_samples, gate_samples) = sanitize_probe_durations(gate_sec, total_sec, sr);
    let tail_samples = total_samples.saturating_sub(gate_samples);
    let vel = velocity.clamp(1, 127) as i32;

    let mut mono = vec![0.0f32; total_samples];
    let mut left = vec![0.0f32; total_samples];
    let mut right = vec![0.0f32; total_samples];

    for layer in layers {
        let (bank, prog, gain, pitch) = sanitize_mix_layer(layer, midi_pitch);
        if gain <= 0.0 {
            continue;
        }

        let mut synth = Synthesizer::new(&sf2, &settings)
            .map_err(|e| format!("Failed to create rustysynth Synthesizer: {}", e))?;
        let ch = if bank == 128 { 9 } else { 0 };
        if bank != 128 {
            synth.process_midi_message(ch, 0xB0, 0x00, bank);
        }
        synth.process_midi_message(ch, 0xC0, prog, 0);
        synth.note_on(ch, pitch, vel);

        if gate_samples > 0 {
            synth.render(&mut left[..gate_samples], &mut right[..gate_samples]);
        }
        synth.note_off(ch, pitch);
        if tail_samples > 0 {
            synth.render(&mut left[gate_samples..], &mut right[gate_samples..]);
        }

        for i in 0..total_samples {
            mono[i] += 0.5 * (left[i] + right[i]) * gain;
        }
    }

    peak_normalize_mono(&mut mono, 0.85);
    Ok(mono)
}

/// Deterministic fallback probe synthesizer used when no `.sf2` file is provided or loading fails.
pub fn render_fallback_probe(
    progs: &[i32],
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: bool,
) -> Vec<f32> {
    let sr = sample_rate.max(8000);
    let (total_samples, gate_samples) = sanitize_probe_durations(gate_sec, total_sec, sr);
    let mut out = vec![0.0f32; total_samples];

    let primary_prog = progs.first().copied().unwrap_or(0).clamp(0, 127);
    let f0 = 440.0 * 2.0f32.powf((midi_pitch.clamp(0, 127) - 69) as f32 / 12.0);

    if is_perc {
        // Deterministic percussive transient + tonal thump/noise burst
        let mut rng_state: u32 = (midi_pitch as u32).wrapping_mul(2654435761) ^ 0x9E3779B9;
        let is_kick = matches!(midi_pitch, 35 | 36 | 41 | 43 | 45);
        let is_snare = matches!(midi_pitch, 38 | 40);
        for (i, sample) in out.iter_mut().enumerate() {
            let t = i as f32 / sr as f32;
            rng_state = rng_state.wrapping_mul(1664525).wrapping_add(1013904223);
            let noise = ((rng_state >> 9) as f32 / ((1u32 << 23) as f32)) * 2.0 - 1.0;

            let val = if is_kick {
                let sweep_f = 55.0 + 110.0 * (-t * 28.0).exp();
                let env = (-t * 14.0).exp();
                (TAU * sweep_f * t).sin() * env * 0.9 + noise * (-t * 45.0).exp() * 0.15
            } else if is_snare {
                let tone = (TAU * 185.0 * t).sin() * (-t * 24.0).exp() * 0.45;
                let n_env = (-t * 18.0).exp();
                tone + noise * n_env * 0.7
            } else {
                // Hi-hat / cymbal / metallic percussion
                let decay = if matches!(midi_pitch, 49 | 51 | 52 | 55 | 57 | 59) {
                    6.0
                } else {
                    28.0
                };
                noise * (-t * decay).exp() * 0.75
            };
            *sample = val.clamp(-1.0, 1.0);
        }
        return out;
    }

    // GM Sound Effects (120..=127): noise-dominant textures (Seashore, Breath, Applause, Gunshot, etc.)
    if matches!(primary_prog, 121 | 122 | 125 | 126 | 127) {
        let mut rng_state: u32 = (primary_prog as u32).wrapping_mul(2654435761) ^ 0xA5A5_5A5A;
        let mut lp = 0.0f32;
        let alpha = match primary_prog {
            122 => 0.14, // Seashore: low-passed ocean surf noise
            121 => 0.22, // Breath Noise
            125 => 0.18, // Helicopter
            126 => 0.35, // Applause
            _ => 0.50,   // Gunshot
        };
        let (att_s, rel_r) = match primary_prog {
            122 => (0.18, 2.5), // Seashore slow swell & fade
            126 => (0.08, 4.0),
            127 => (0.002, 16.0),
            _ => (0.04, 6.0),
        };
        for (i, sample) in out.iter_mut().enumerate() {
            let t = i as f32 / sr as f32;
            rng_state = rng_state.wrapping_mul(1664525).wrapping_add(1013904223);
            let raw = ((rng_state >> 9) as f32 / ((1u32 << 23) as f32)) * 2.0 - 1.0;
            lp += alpha * (raw - lp);
            let env = if i < gate_samples {
                if t < att_s { t / att_s.max(1e-4) } else { 1.0 }
            } else {
                let t_rel = (i - gate_samples) as f32 / sr as f32;
                (-t_rel * rel_r).exp()
            };
            *sample = (lp * env * 0.95).clamp(-1.0, 1.0);
        }
        return out;
    }

    // Melodic deterministic additive synth shaped by GM program family
    let family = primary_prog / 8;
    let (att_sec, decay_rate, sustain_lvl, rel_rate, bright) = match family {
        0 | 1 => (0.004, 5.5, 0.25, 10.0, 0.75), // Piano / Chromatic Perc
        2 | 3 => (0.015, 1.5, 0.85, 9.0, 0.80),  // Organ / Guitar
        4 => (0.008, 4.0, 0.45, 11.0, 0.60),     // Bass
        5 | 6 => (0.045, 1.2, 0.82, 5.5, 0.70),  // Strings / Ensemble
        7 | 8 => (0.025, 2.0, 0.78, 8.0, 0.85),  // Brass / Reed
        9 => (0.030, 1.5, 0.80, 7.0, 0.40),      // Pipe / Flute
        _ => (0.012, 2.5, 0.70, 8.0, 0.75),      // Synth / Other
    };

    let mut peak = 0.0f32;
    for (i, sample) in out.iter_mut().enumerate() {
        let t = i as f32 / sr as f32;
        let env = if i < gate_samples {
            if t < att_sec {
                t / att_sec.max(1e-4)
            } else {
                sustain_lvl + (1.0 - sustain_lvl) * (-(t - att_sec) * decay_rate).exp()
            }
        } else {
            let t_rel = (i - gate_samples) as f32 / sr as f32;
            let gate_t = gate_samples as f32 / sr as f32;
            let gate_env = if gate_t < att_sec {
                gate_t / att_sec.max(1e-4)
            } else {
                sustain_lvl + (1.0 - sustain_lvl) * (-(gate_t - att_sec) * decay_rate).exp()
            };
            gate_env * (-t_rel * rel_rate).exp()
        };

        let mut sig = 0.0f32;
        for h in 1..=6 {
            let hf = f0 * h as f32;
            if hf >= (sr as f32 * 0.45) {
                break;
            }
            let amp = 1.0 / (h as f32).powf(1.35 - 0.55 * bright);
            sig += amp * (TAU * hf * t).sin();
        }
        let val = sig * env * 0.55;
        *sample = val;
        let a = val.abs();
        if a > peak {
            peak = a;
        }
    }

    if peak > 1.0 {
        let scale = 0.98 / peak;
        for s in &mut out {
            *s *= scale;
        }
    }

    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fallback_probe_melodic_and_perc_produce_bounded_audio() {
        let mel = render_fallback_probe(&[40], 60, 0.35, 0.55, 22050, false);
        assert_eq!(mel.len(), (0.55f32 * 22050.0).round() as usize);
        let max_mel = mel.iter().map(|v| v.abs()).fold(0.0f32, f32::max);
        assert!(max_mel > 0.1 && max_mel <= 1.0);

        let perc = render_fallback_probe(&[0], 36, 0.15, 0.35, 22050, true);
        assert_eq!(perc.len(), (0.35f32 * 22050.0).round() as usize);
        let max_perc = perc.iter().map(|v| v.abs()).fold(0.0f32, f32::max);
        assert!(max_perc > 0.1 && max_perc <= 1.0);
    }

    #[test]
    fn missing_sf2_returns_err() {
        let res = render_sf2_probe("nonexistent_font_12345.sf2", &[0], 60, 0.25, 0.40, 22050, false);
        assert!(res.is_err());
    }

    #[test]
    fn combo_probe_layer_validation_empty_fallback_and_normalization() {
        // 1. Sf2MixLayer validation & clamping
        let clamped_low = sanitize_mix_layer(
            &Sf2MixLayer {
                bank: -5,
                prog: -1,
                gain: -0.25,
                transpose: -200,
            },
            60,
        );
        assert_eq!(clamped_low, (0, 0, 0.0, 0));

        let clamped_high = sanitize_mix_layer(
            &Sf2MixLayer {
                bank: 200,
                prog: 150,
                gain: f32::NAN,
                transpose: 200,
            },
            60,
        );
        assert_eq!(clamped_high, (128, 127, 0.0, 127));

        let valid = sanitize_mix_layer(
            &Sf2MixLayer {
                bank: 1,
                prog: 48,
                gain: 0.6,
                transpose: -12,
            },
            60,
        );
        assert_eq!(valid, (1, 48, 0.6, 48));

        // 2. Empty-layer fallback / missing SF2 error parity with render_sf2_probe_with_vel
        let empty_err =
            render_sf2_combo_probe("nonexistent_font_12345.sf2", &[], 60, 0.25, 0.40, 22050, 96);
        assert!(empty_err.is_err());

        let layered_err = render_sf2_combo_probe(
            "nonexistent_font_12345.sf2",
            &[Sf2MixLayer {
                bank: 0,
                prog: 0,
                gain: 1.0,
                transpose: 0,
            }],
            60,
            0.25,
            0.40,
            22050,
            96,
        );
        assert!(layered_err.is_err());

        // 3. Peak-normalization to 0.85 for active signals, untouched below 1e-5 floor
        let mut quiet = vec![0.0f32, 0.02, -0.04, 0.01];
        peak_normalize_mono(&mut quiet, 0.85);
        let peak_after = quiet.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
        assert!((peak_after - 0.85).abs() < 1e-5);
        assert!((quiet[1] - 0.425).abs() < 1e-5);

        let mut silent = vec![0.0f32, 5e-6, -5e-6];
        peak_normalize_mono(&mut silent, 0.85);
        assert!((silent[1] - 5e-6).abs() < 1e-9);
    }
}
