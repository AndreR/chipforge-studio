use rustysynth::{SoundFont, Synthesizer, SynthesizerSettings};
use std::borrow::Borrow;
use std::f32::consts::TAU;
use std::fs::File;
use std::path::Path;
use std::sync::{Arc, LazyLock, Mutex};

const SF2_CACHE_CAPACITY: usize = 4;

struct LruCache<K, V> {
    entries: Vec<(K, V)>,
    capacity: usize,
}

impl<K: Eq, V: Clone> LruCache<K, V> {
    fn new(capacity: usize) -> Self {
        Self {
            entries: Vec::with_capacity(capacity),
            capacity: capacity.max(1),
        }
    }

    fn get<Q>(&mut self, key: &Q) -> Option<V>
    where
        K: Borrow<Q>,
        Q: Eq + ?Sized,
    {
        let idx = self.entries.iter().position(|(k, _)| k.borrow() == key)?;
        if idx + 1 < self.entries.len() {
            self.entries[idx..].rotate_left(1);
        }
        self.entries.last().map(|(_, v)| v.clone())
    }

    fn insert(&mut self, key: K, val: V) -> V {
        if let Some(idx) = self.entries.iter().position(|(k, _)| k == &key) {
            if idx + 1 < self.entries.len() {
                self.entries[idx..].rotate_left(1);
            }
            return self.entries.last().map(|(_, v)| v.clone()).unwrap_or(val);
        }
        while self.entries.len() >= self.capacity {
            self.entries.remove(0);
        }
        self.entries.push((key, val.clone()));
        val
    }
}

static SF2_CACHE: LazyLock<Mutex<LruCache<String, Arc<SoundFont>>>> =
    LazyLock::new(|| Mutex::new(LruCache::new(SF2_CACHE_CAPACITY)));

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

/// Loads and caches a SoundFont2 file by canonical path in a bounded LRU cache (`capacity = 4`)
/// so active SoundFonts are reused without retaining arbitrary historical files forever.
pub fn load_soundfont_cached(sf2_path: &str) -> Result<Arc<SoundFont>, String> {
    let trimmed = sf2_path.trim();
    if trimmed.is_empty() {
        return Err("Empty SoundFont path".to_string());
    }
    let canonical = std::fs::canonicalize(Path::new(trimmed))
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_else(|_| trimmed.to_string());

    {
        let mut cache = SF2_CACHE
            .lock()
            .map_err(|_| "SF2 cache mutex poisoned".to_string())?;
        if let Some(sf2) = cache.get(canonical.as_str()) {
            return Ok(sf2);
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
    Ok(cache.insert(canonical, sf2))
}

/// Inspects a bank-0 GM preset in `sf2_path` and returns its effective playable MIDI key range
/// `(min_key, max_key)`, clamped to `24..=103` with at least a 12-semitone span.
///
/// Intersects non-global preset regions with their instrument regions and trims open-ended GM outer
/// zones (`<= 12` / `>= 115`) using valid zone root keys so extreme low/high out-of-range pitches
/// are avoided. Falls back to `(36, 84)` if the preset or intersecting zones are missing.
pub fn get_sf2_program_keyrange(sf2_path: &str, gm_program: i32) -> Result<(i32, i32), String> {
    let sf2 = load_soundfont_cached(sf2_path)?;
    let Some(preset) = sf2
        .get_presets()
        .iter()
        .find(|p| p.get_bank_number() == 0 && p.get_patch_number() == gm_program)
    else {
        return Ok((36, 84));
    };

    let instruments = sf2.get_instruments();
    let sample_headers = sf2.get_sample_headers();
    let mut raw_lo = i32::MAX;
    let mut raw_hi = i32::MIN;
    let mut min_root = i32::MAX;
    let mut max_root = i32::MIN;
    let mut has_zone = false;

    for p_reg in preset.get_regions() {
        let p_lo = p_reg.get_key_range_start().clamp(0, 127);
        let p_hi = p_reg.get_key_range_end().clamp(0, 127);
        if p_lo > p_hi {
            continue;
        }
        let Some(inst) = instruments.get(p_reg.get_instrument_id()) else {
            continue;
        };
        for i_reg in inst.get_regions() {
            let i_lo = i_reg.get_key_range_start().clamp(0, 127);
            let i_hi = i_reg.get_key_range_end().clamp(0, 127);
            let zone_lo = p_lo.max(i_lo);
            let zone_hi = p_hi.min(i_hi);
            if zone_lo > zone_hi {
                continue;
            }
            has_zone = true;
            raw_lo = raw_lo.min(zone_lo);
            raw_hi = raw_hi.max(zone_hi);

            let rk = i_reg.get_root_key();
            let sample_orig = sample_headers
                .get(i_reg.get_sample_id())
                .map(|s| s.get_original_pitch())
                .unwrap_or(-1);
            let valid_root = if rk == 0 && (1..=127).contains(&sample_orig) {
                Some(sample_orig)
            } else if (1..=127).contains(&rk) && rk != sample_orig {
                Some(rk)
            } else if (21..=108).contains(&sample_orig) {
                Some(sample_orig)
            } else if (1..=127).contains(&rk) {
                Some(rk)
            } else {
                None
            };
            if let Some(root) = valid_root {
                min_root = min_root.min(root);
                max_root = max_root.max(root);
            }
        }
    }

    if !has_zone {
        return Ok((36, 84));
    }

    let mut min_key = raw_lo;
    let mut max_key = raw_hi;
    if min_root <= max_root {
        if min_key <= 12 && max_key >= 115 && (max_root - min_root) < 12 {
            min_key = (min_root - 18).max(24);
            max_key = (min_root + 18).min(103);
        } else {
            if min_key <= 12 {
                min_key = min_root.saturating_sub(3).max(min_key);
            }
            if max_key >= 115 {
                max_key = (max_root + 3).min(max_key);
            }
        }
    }

    min_key = min_key.clamp(24, 103);
    max_key = max_key.clamp(24, 103);
    if max_key < min_key + 12 {
        max_key = (min_key + 12).min(103);
        if max_key < min_key + 12 {
            min_key = (max_key - 12).max(24);
        }
    }
    Ok((min_key, max_key))
}

/// Computes a deterministic 64-bit FNV-1a hash of the SF2 sample/zone definition for a
/// percussion note (`bank == 128`, `patch == kit_prog`, `midi_note`), returning `0` if missing.
/// Two drum kits that share an identical sample and zone parameters produce the exact same hash,
/// enabling lossless aliasing instead of redundant GPU training.
pub fn get_sf2_drum_note_hash(
    sf2_path: &str,
    kit_prog: i32,
    midi_note: i32,
) -> Result<u64, String> {
    if !(0..=127).contains(&kit_prog) || !(0..=127).contains(&midi_note) {
        return Ok(0);
    }
    let sf2 = load_soundfont_cached(sf2_path)?;
    let Some(preset) = sf2
        .get_presets()
        .iter()
        .find(|p| p.get_bank_number() == 128 && p.get_patch_number() == kit_prog)
    else {
        return Ok(0);
    };

    let instruments = sf2.get_instruments();
    let sample_headers = sf2.get_sample_headers();
    let mut h = 0xCBF2_9CE4_8422_2325u64;
    let mix = |h: &mut u64, v: u64| {
        *h ^= v;
        *h = h.wrapping_mul(0x0100_0000_01B3);
    };
    const PROBE_VEL: i32 = 100;
    let mut matched = 0u64;
    for p_reg in preset.get_regions() {
        let p_lo = p_reg.get_key_range_start().clamp(0, 127);
        let p_hi = p_reg.get_key_range_end().clamp(0, 127);
        let p_vlo = p_reg.get_velocity_range_start().clamp(0, 127);
        let p_vhi = p_reg.get_velocity_range_end().clamp(0, 127);
        if midi_note < p_lo || midi_note > p_hi || PROBE_VEL < p_vlo || PROBE_VEL > p_vhi {
            continue;
        }
        let Some(inst) = instruments.get(p_reg.get_instrument_id()) else {
            continue;
        };
        for i_reg in inst.get_regions() {
            let i_lo = i_reg.get_key_range_start().clamp(0, 127);
            let i_hi = i_reg.get_key_range_end().clamp(0, 127);
            let i_vlo = i_reg.get_velocity_range_start().clamp(0, 127);
            let i_vhi = i_reg.get_velocity_range_end().clamp(0, 127);
            if midi_note < i_lo || midi_note > i_hi || PROBE_VEL < i_vlo || PROBE_VEL > i_vhi {
                continue;
            }
            let sid = i_reg.get_sample_id();
            let Some(sh) = sample_headers.get(sid) else {
                continue;
            };
            matched += 1;
            mix(&mut h, sid as u64);
            mix(&mut h, i_reg.get_root_key() as u64);
            mix(&mut h, i_reg.get_coarse_tune() as i64 as u64);
            mix(&mut h, i_reg.get_fine_tune() as i64 as u64);
            mix(&mut h, i_reg.get_scale_tuning() as i64 as u64);
            mix(&mut h, i_reg.get_sample_modes() as u64);
            mix(&mut h, i_reg.get_pan().to_bits() as u64);
            mix(&mut h, i_reg.get_initial_attenuation().to_bits() as u64);
            mix(&mut h, i_reg.get_initial_filter_cutoff_frequency().to_bits() as u64);
            mix(&mut h, i_reg.get_initial_filter_q().to_bits() as u64);
            mix(&mut h, i_reg.get_delay_volume_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_attack_volume_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_hold_volume_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_decay_volume_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_sustain_volume_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_release_volume_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_delay_modulation_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_attack_modulation_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_hold_modulation_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_decay_modulation_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_sustain_modulation_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_release_modulation_envelope().to_bits() as u64);
            mix(&mut h, i_reg.get_modulation_envelope_to_pitch() as i64 as u64);
            mix(&mut h, i_reg.get_modulation_envelope_to_filter_cutoff_frequency() as i64 as u64);
            mix(&mut h, i_reg.get_frequency_modulation_lfo().to_bits() as u64);
            mix(&mut h, i_reg.get_modulation_lfo_to_pitch() as i64 as u64);
            mix(&mut h, i_reg.get_modulation_lfo_to_filter_cutoff_frequency() as i64 as u64);
            mix(&mut h, i_reg.get_modulation_lfo_to_volume().to_bits() as u64);
            mix(&mut h, p_reg.get_coarse_tune() as i64 as u64);
            mix(&mut h, p_reg.get_fine_tune() as i64 as u64);
            mix(&mut h, p_reg.get_scale_tuning() as i64 as u64);
            mix(&mut h, p_reg.get_pan().to_bits() as u64);
            mix(&mut h, p_reg.get_initial_attenuation().to_bits() as u64);
            mix(&mut h, p_reg.get_initial_filter_cutoff_frequency().to_bits() as u64);
            mix(&mut h, p_reg.get_initial_filter_q().to_bits() as u64);
            mix(&mut h, p_reg.get_delay_volume_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_attack_volume_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_hold_volume_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_decay_volume_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_sustain_volume_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_release_volume_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_delay_modulation_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_attack_modulation_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_hold_modulation_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_decay_modulation_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_sustain_modulation_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_release_modulation_envelope().to_bits() as u64);
            mix(&mut h, p_reg.get_modulation_envelope_to_pitch() as i64 as u64);
            mix(&mut h, p_reg.get_modulation_envelope_to_filter_cutoff_frequency() as i64 as u64);
            mix(&mut h, p_reg.get_frequency_modulation_lfo().to_bits() as u64);
            mix(&mut h, p_reg.get_modulation_lfo_to_pitch() as i64 as u64);
            mix(&mut h, p_reg.get_modulation_lfo_to_filter_cutoff_frequency() as i64 as u64);
            mix(&mut h, p_reg.get_modulation_lfo_to_volume().to_bits() as u64);
            mix(&mut h, sh.get_start() as u64);
            mix(&mut h, sh.get_end() as u64);
            mix(&mut h, sh.get_start_loop() as u64);
            mix(&mut h, sh.get_end_loop() as u64);
            mix(&mut h, sh.get_sample_rate() as u64);
            mix(&mut h, sh.get_original_pitch() as u64);
            mix(&mut h, sh.get_pitch_correction() as i64 as u64);
        }
    }
    if matched == 0 {
        return Ok(0);
    }
    mix(&mut h, matched);
    Ok(if h == 0 { 1 } else { h })
}

/// Configuration for rendering a single SF2 probe note (or layered GM programs).
#[derive(Clone, Copy, Debug)]
pub struct ProbeRenderRequest<'a> {
    pub sf2_path: &'a str,
    pub progs: &'a [i32],
    pub midi_pitch: i32,
    pub gate_sec: f32,
    pub total_sec: f32,
    pub sample_rate: u32,
    pub is_perc: bool,
    pub velocity: u8,
    pub cc7: u8,
    pub cc11: u8,
    pub normalize_peak: bool,
}

impl<'a> ProbeRenderRequest<'a> {
    /// Builds a peak-normalized (`0.85`) probe request with default GM velocity
    /// (`96` melodic / `100` percussion), `CC7 = 100`, and `CC11 = 127`.
    pub fn normalized(
        sf2_path: &'a str,
        progs: &'a [i32],
        midi_pitch: i32,
        gate_sec: f32,
        total_sec: f32,
        sample_rate: u32,
        is_perc: bool,
    ) -> Self {
        Self {
            sf2_path,
            progs,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            is_perc,
            velocity: if is_perc { 100 } else { 96 },
            cc7: 100,
            cc11: 127,
            normalize_peak: true,
        }
    }
}

/// Configuration for rendering a multi-layer SF2 combo probe (`Sf2MixLayer` stack).
#[derive(Clone, Copy, Debug)]
pub struct ComboProbeRenderRequest<'a> {
    pub sf2_path: &'a str,
    pub layers: &'a [Sf2MixLayer],
    pub midi_pitch: i32,
    pub gate_sec: f32,
    pub total_sec: f32,
    pub sample_rate: u32,
    pub velocity: u8,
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

/// Renders a single SF2 probe note (or layered GM programs) using `rustysynth` according to `req`.
pub fn render_sf2_probe(req: &ProbeRenderRequest<'_>) -> Result<Vec<f32>, String> {
    let sf2 = load_soundfont_cached(req.sf2_path)?;
    let sr = req.sample_rate.max(8000);
    let mut settings = SynthesizerSettings::new(sr as i32);
    settings.enable_reverb_and_chorus = false;

    let mut synth = Synthesizer::new(&sf2, &settings)
        .map_err(|e| format!("Failed to create rustysynth Synthesizer: {}", e))?;

    let (total_samples, gate_samples) = sanitize_probe_durations(req.gate_sec, req.total_sec, sr);
    let tail_samples = total_samples.saturating_sub(gate_samples);

    let pitch = req.midi_pitch.clamp(0, 127);
    let vel = req.velocity.clamp(1, 127) as i32;
    let cc7_i32 = req.cc7.min(127) as i32;
    let cc11_i32 = req.cc11.min(127) as i32;
    let mut active_channels: Vec<i32> = Vec::new();

    let apply_ccs = |s: &mut Synthesizer, ch: i32| {
        if cc7_i32 != 100 {
            s.process_midi_message(ch, 0xB0, 7, cc7_i32);
        }
        if cc11_i32 != 127 {
            s.process_midi_message(ch, 0xB0, 11, cc11_i32);
        }
    };

    if req.is_perc {
        if let Some(&kit_prog) = req.progs.first() {
            let p_clamped = kit_prog.clamp(0, 127);
            if p_clamped > 0 {
                synth.process_midi_message(9, 0xC0, p_clamped, 0);
            }
        }
        apply_ccs(&mut synth, 9);
        synth.note_on(9, pitch, vel);
        active_channels.push(9);
    } else if req.progs.is_empty() {
        synth.process_midi_message(0, 0xC0, 0, 0);
        apply_ccs(&mut synth, 0);
        synth.note_on(0, pitch, vel);
        active_channels.push(0);
    } else {
        for (idx, &prog) in req.progs.iter().enumerate() {
            let ch = if idx >= 9 { idx + 1 } else { idx };
            if ch >= 16 {
                break;
            }
            let ch_i32 = ch as i32;
            let p_clamped = prog.clamp(0, 127);
            synth.process_midi_message(ch_i32, 0xC0, p_clamped, 0);
            apply_ccs(&mut synth, ch_i32);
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

    if req.normalize_peak {
        // Peak-normalize non-silent SF2 probe renders (`peak > 1e-5`) to 0.85 so quiet presets
        // (e.g. MuseScore Piano ~ -51 dB) stay well above loss floors and match A/B WAV loudness.
        peak_normalize_mono(&mut mono, 0.85);
    }

    Ok(mono)
}

/// Renders a multi-layer SF2 combo probe by synthesizing each `Sf2MixLayer` on an isolated
/// `Synthesizer` instance (avoiding channel/bank collisions across >16 layers or drum channel 9),
/// scaling each mono mix by `layer.gain.max(0.0)`, summing, and peak-normalizing to `0.85`.
pub fn render_sf2_combo_probe(req: &ComboProbeRenderRequest<'_>) -> Result<Vec<f32>, String> {
    let sf2 = load_soundfont_cached(req.sf2_path)?;
    if req.layers.is_empty() {
        let mut fallback = ProbeRenderRequest::normalized(
            req.sf2_path,
            &[0],
            req.midi_pitch,
            req.gate_sec,
            req.total_sec,
            req.sample_rate,
            false,
        );
        fallback.velocity = req.velocity;
        return render_sf2_probe(&fallback);
    }

    let sr = req.sample_rate.max(8000);
    let mut settings = SynthesizerSettings::new(sr as i32);
    settings.enable_reverb_and_chorus = false;

    let (total_samples, gate_samples) = sanitize_probe_durations(req.gate_sec, req.total_sec, sr);
    let tail_samples = total_samples.saturating_sub(gate_samples);
    let vel = req.velocity.clamp(1, 127) as i32;

    let mut mono = vec![0.0f32; total_samples];
    let mut left = vec![0.0f32; total_samples];
    let mut right = vec![0.0f32; total_samples];

    for layer in req.layers {
        let (bank, prog, gain, pitch) = sanitize_mix_layer(layer, req.midi_pitch);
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
pub(crate) struct TempSf2File {
    pub(crate) path: std::path::PathBuf,
}

#[cfg(test)]
impl TempSf2File {
    pub(crate) fn new(tag: &str) -> Self {
        static SEQ: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
        let id = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let path = std::env::temp_dir().join(format!(
            "cf_test_{tag}_{}_{}.sf2",
            std::process::id(),
            id
        ));
        std::fs::write(&path, build_minimal_test_sf2_bytes()).expect("write minimal test SF2");
        Self { path }
    }

    pub(crate) fn as_str(&self) -> &str {
        self.path.to_str().expect("temp SF2 path must be valid UTF-8")
    }
}

#[cfg(test)]
impl Drop for TempSf2File {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.path);
    }
}

#[cfg(test)]
pub(crate) fn build_minimal_test_sf2_bytes() -> Vec<u8> {
    fn push_chunk(dst: &mut Vec<u8>, id: &[u8; 4], payload: &[u8]) {
        dst.extend_from_slice(id);
        dst.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        dst.extend_from_slice(payload);
        if !payload.len().is_multiple_of(2) {
            dst.push(0);
        }
    }
    fn push_list(dst: &mut Vec<u8>, list_type: &[u8; 4], body: &[u8]) {
        let mut payload = Vec::with_capacity(4 + body.len());
        payload.extend_from_slice(list_type);
        payload.extend_from_slice(body);
        push_chunk(dst, b"LIST", &payload);
    }
    fn fixed_name(s: &str) -> [u8; 20] {
        let mut out = [0u8; 20];
        let b = s.as_bytes();
        let n = b.len().min(19);
        out[..n].copy_from_slice(&b[..n]);
        out
    }

    // INFO list
    let mut info = Vec::new();
    push_chunk(&mut info, b"ifil", &[2, 0, 1, 0]);
    push_chunk(&mut info, b"isng", b"EMU8000\0");
    push_chunk(&mut info, b"INAM", b"TestSF2\0");

    // sdta list: 200-sample 440 Hz sine wave at ~22050 Hz (50 samples/period -> 4 exact periods)
    let n_samp = 200usize;
    let mut smpl = Vec::with_capacity((n_samp + 46) * 2);
    for i in 0..n_samp {
        let v = ((i as f64 / 50.0) * std::f64::consts::TAU).sin();
        let s16 = (v * 16000.0).round() as i16;
        smpl.extend_from_slice(&s16.to_le_bytes());
    }
    for _ in 0..46 {
        smpl.extend_from_slice(&0i16.to_le_bytes());
    }
    let mut sdta = Vec::new();
    push_chunk(&mut sdta, b"smpl", &smpl);

    // pdta list: bank 0 presets 0 (Piano, full range), 40 (Violin, 55..=96), 42 (Cello, 36..=76)
    let mut phdr = Vec::new();
    let push_phdr = |dst: &mut Vec<u8>, name: &str, preset: u16, bank: u16, bag: u16| {
        dst.extend_from_slice(&fixed_name(name));
        dst.extend_from_slice(&preset.to_le_bytes());
        dst.extend_from_slice(&bank.to_le_bytes());
        dst.extend_from_slice(&bag.to_le_bytes());
        dst.extend_from_slice(&[0u8; 12]);
    };
    push_phdr(&mut phdr, "TestPiano", 0, 0, 0);
    push_phdr(&mut phdr, "TestViolin", 40, 0, 1);
    push_phdr(&mut phdr, "TestCello", 42, 0, 2);
    push_phdr(&mut phdr, "EOP", 0, 0, 3);

    let mut pbag = Vec::new();
    for gen_idx in [0u16, 1, 3, 5] {
        pbag.extend_from_slice(&gen_idx.to_le_bytes());
        pbag.extend_from_slice(&0u16.to_le_bytes());
    }

    let pmod = [0u8; 10];

    let mut pgen = Vec::new();
    let push_gen = |dst: &mut Vec<u8>, oper: u16, amount: u16| {
        dst.extend_from_slice(&oper.to_le_bytes());
        dst.extend_from_slice(&amount.to_le_bytes());
    };
    // Preset 0: instrument 0
    push_gen(&mut pgen, 41, 0);
    // Preset 40: keyRange 55..=96 + instrument 0
    push_gen(&mut pgen, 43, 55u16 | (96u16 << 8));
    push_gen(&mut pgen, 41, 0);
    // Preset 42: keyRange 36..=76 + instrument 0
    push_gen(&mut pgen, 43, 36u16 | (76u16 << 8));
    push_gen(&mut pgen, 41, 0);
    // Terminal pgen
    pgen.extend_from_slice(&[0u8; 4]);

    let mut inst = Vec::new();
    inst.extend_from_slice(&fixed_name("TestInst"));
    inst.extend_from_slice(&0u16.to_le_bytes());
    inst.extend_from_slice(&fixed_name("EOI"));
    inst.extend_from_slice(&1u16.to_le_bytes());

    let mut ibag = Vec::new();
    ibag.extend_from_slice(&0u16.to_le_bytes());
    ibag.extend_from_slice(&0u16.to_le_bytes());
    ibag.extend_from_slice(&3u16.to_le_bytes());
    ibag.extend_from_slice(&0u16.to_le_bytes());

    let imod = [0u8; 10];

    let mut igen = Vec::new();
    push_gen(&mut igen, 54, 1); // sampleModes = loop continuously
    push_gen(&mut igen, 58, 69); // overridingRootKey = 69
    push_gen(&mut igen, 53, 0); // sampleID = 0
    igen.extend_from_slice(&[0u8; 4]);

    let mut shdr = Vec::new();
    shdr.extend_from_slice(&fixed_name("Sine"));
    shdr.extend_from_slice(&0u32.to_le_bytes()); // start
    shdr.extend_from_slice(&(n_samp as u32).to_le_bytes()); // end
    shdr.extend_from_slice(&0u32.to_le_bytes()); // startLoop
    shdr.extend_from_slice(&(n_samp as u32).to_le_bytes()); // endLoop
    shdr.extend_from_slice(&22050u32.to_le_bytes()); // sampleRate
    shdr.push(69u8); // origPitch
    shdr.push(0u8); // pitchCorrection
    shdr.extend_from_slice(&0u16.to_le_bytes()); // sampleLink
    shdr.extend_from_slice(&1u16.to_le_bytes()); // monoSample
    shdr.extend_from_slice(&[0u8; 46]); // EOS

    let mut pdta = Vec::new();
    push_chunk(&mut pdta, b"phdr", &phdr);
    push_chunk(&mut pdta, b"pbag", &pbag);
    push_chunk(&mut pdta, b"pmod", &pmod);
    push_chunk(&mut pdta, b"pgen", &pgen);
    push_chunk(&mut pdta, b"inst", &inst);
    push_chunk(&mut pdta, b"ibag", &ibag);
    push_chunk(&mut pdta, b"imod", &imod);
    push_chunk(&mut pdta, b"igen", &igen);
    push_chunk(&mut pdta, b"shdr", &shdr);

    let mut body = Vec::new();
    body.extend_from_slice(b"sfbk");
    push_list(&mut body, b"INFO", &info);
    push_list(&mut body, b"sdta", &sdta);
    push_list(&mut body, b"pdta", &pdta);

    let mut riff = Vec::with_capacity(8 + body.len());
    riff.extend_from_slice(b"RIFF");
    riff.extend_from_slice(&(body.len() as u32).to_le_bytes());
    riff.extend_from_slice(&body);
    riff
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
    fn sf2_lru_cache_bounds_capacity_and_evicts_lru() {
        let mut cache = LruCache::new(3);
        assert_eq!(cache.insert("a".to_string(), 1usize), 1);
        assert_eq!(cache.insert("b".to_string(), 2usize), 2);
        assert_eq!(cache.insert("c".to_string(), 3usize), 3);
        // Accessing "a" promotes it to MRU, making "b" the LRU entry.
        assert_eq!(cache.get("a"), Some(1));
        // Inserting "d" must evict "b", keeping "a", "c", "d".
        assert_eq!(cache.insert("d".to_string(), 4usize), 4);
        assert_eq!(cache.get("b"), None);
        assert_eq!(cache.get("a"), Some(1));
        assert_eq!(cache.get("c"), Some(3));
        assert_eq!(cache.get("d"), Some(4));
        assert_eq!(SF2_CACHE_CAPACITY, 4);
    }

    #[test]
    fn missing_sf2_returns_err() {
        let req = ProbeRenderRequest::normalized(
            "nonexistent_font_12345.sf2",
            &[0],
            60,
            0.25,
            0.40,
            22050,
            false,
        );
        let res = render_sf2_probe(&req);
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

        // 2. Empty-layer fallback / missing SF2 error parity with ProbeRenderRequest
        let empty_err = render_sf2_combo_probe(&ComboProbeRenderRequest {
            sf2_path: "nonexistent_font_12345.sf2",
            layers: &[],
            midi_pitch: 60,
            gate_sec: 0.25,
            total_sec: 0.40,
            sample_rate: 22050,
            velocity: 96,
        });
        assert!(empty_err.is_err());

        let layered_err = render_sf2_combo_probe(&ComboProbeRenderRequest {
            sf2_path: "nonexistent_font_12345.sf2",
            layers: &[Sf2MixLayer {
                bank: 0,
                prog: 0,
                gain: 1.0,
                transpose: 0,
            }],
            midi_pitch: 60,
            gate_sec: 0.25,
            total_sec: 0.40,
            sample_rate: 22050,
            velocity: 96,
        });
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

    #[test]
    fn get_sf2_program_keyrange_handles_missing_and_musescore_presets() {
        assert!(get_sf2_program_keyrange("nonexistent_font_12345.sf2", 40).is_err());

        let tmp_sf2 = TempSf2File::new("keyrange");
        let sf2_path = tmp_sf2.as_str();

        let (v_min, v_max) =
            get_sf2_program_keyrange(sf2_path, 40).expect("Violin GM 40 keyrange");
        assert!(v_min >= 50, "Expected Violin min_key >= 50, got {}", v_min);
        assert!(v_max >= v_min + 12 && v_max <= 103);

        let (c_min, c_max) =
            get_sf2_program_keyrange(sf2_path, 42).expect("Cello GM 42 keyrange");
        assert!(c_min <= 42, "Expected Cello min_key <= 42, got {}", c_min);
        assert!(c_max >= c_min + 12 && c_max <= 103);

        let fallback = get_sf2_program_keyrange(sf2_path, 999).expect("Fallback keyrange");
        assert_eq!(fallback, (36, 84));
    }
}
