use super::{ffi_guard, ptr_mut_checked, slice_from_raw_checked, write_f32_out};
use crate::sf2_synth::{
    get_sf2_drum_note_hash, get_sf2_program_keyrange, load_soundfont_cached,
    render_fallback_probe, render_sf2_combo_probe, render_sf2_probe,
    sanitize_probe_durations, ComboProbeRenderRequest, ProbeRenderRequest, Sf2MixLayer,
};
use std::ffi::CStr;
use std::os::raw::c_char;
use std::panic::AssertUnwindSafe;

struct Sf2ProbeInternalArgs {
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    velocity: u8,
    out_buf: *mut f32,
    out_len: usize,
}

unsafe fn render_sf2_probe_internal(args: Sf2ProbeInternalArgs) -> usize {
    let Sf2ProbeInternalArgs {
        sf2_path,
        progs,
        num_progs,
        midi_pitch,
        gate_sec,
        total_sec,
        sample_rate,
        is_perc,
        velocity,
        out_buf,
        out_len,
    } = args;
    if out_buf.is_null() || out_len == 0 {
        return sanitize_probe_durations(gate_sec, total_sec, sample_rate.max(8000)).0;
    }

    let progs_slice: &[i32] = if num_progs == 0 {
        &[]
    } else {
        match slice_from_raw_checked(progs, num_progs) {
            Some(s) => s,
            None => return 0,
        }
    };

    let sf2_str = if sf2_path.is_null() {
        ""
    } else {
        CStr::from_ptr(sf2_path).to_str().unwrap_or("")
    };

    let perc = is_perc != 0;
    let fallback_with_vel = || {
        let mut w = render_fallback_probe(
            progs_slice,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            perc,
        );
        let ref_vel = if perc { 100u8 } else { 96u8 };
        if velocity != ref_vel {
            let gain = ((velocity.clamp(1, 127) as f32) / (ref_vel as f32))
                .powi(2)
                .clamp(0.05, 1.35);
            for s in &mut w {
                *s = (*s * gain).clamp(-1.0, 1.0);
            }
        }
        w
    };
    let wav = if !sf2_str.trim().is_empty() {
        let req = ProbeRenderRequest {
            sf2_path: sf2_str,
            progs: progs_slice,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            is_perc: perc,
            velocity,
            cc7: 100,
            cc11: 127,
            normalize_peak: true,
        };
        match render_sf2_probe(&req) {
            Ok(w) => w,
            Err(_) => fallback_with_vel(),
        }
    } else {
        fallback_with_vel()
    };

    write_f32_out(&wav, out_buf, out_len)
}

/// Renders a probe note via `rustysynth` from `sf2_path`, or falls back to a deterministic
/// synthetic probe if `sf2_path` is null/empty or fails to load (velocity 96 melodic / 100 perc).
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
///
/// # Safety
///
/// - `sf2_path`, if non-null, must point to a valid NUL-terminated C string.
/// - `progs`, if `num_progs > 0`, must be valid for reading `num_progs` `i32` program numbers.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_probe(
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let vel = if is_perc != 0 { 100 } else { 96 };
            render_sf2_probe_internal(Sf2ProbeInternalArgs {
                sf2_path,
                progs,
                num_progs,
                midi_pitch,
                gate_sec,
                total_sec,
                sample_rate,
                is_perc,
                velocity: vel,
                out_buf,
                out_len,
            })
        }),
    )
}

/// Velocity-aware variant of `chipforge_render_sf2_probe` taking an explicit MIDI velocity (`1..=127`).
///
/// # Safety
///
/// - `sf2_path`, if non-null, must point to a valid NUL-terminated C string.
/// - `progs`, if `num_progs > 0`, must be valid for reading `num_progs` `i32` program numbers.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_probe_vel(
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    velocity: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            render_sf2_probe_internal(Sf2ProbeInternalArgs {
                sf2_path,
                progs,
                num_progs,
                midi_pitch,
                gate_sec,
                total_sec,
                sample_rate,
                is_perc,
                velocity,
                out_buf,
                out_len,
            })
        }),
    )
}

/// Unnormalized SF2 probe with explicit MIDI velocity (`1..=127`), CC7 (`0..=127`), and CC11 (`0..=127`).
/// Preserves intrinsic SoundFont preset gain for song-level loudness calibration.
/// Returns `0` when `sf2_path` is null/empty or fails to load (never fabricates a synthetic fallback).
///
/// # Safety
///
/// - `sf2_path`, if non-null, must point to a valid NUL-terminated C string.
/// - `progs`, if `num_progs > 0`, must be valid for reading `num_progs` `i32` program numbers.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_probe_raw(
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    velocity: u8,
    cc7: u8,
    cc11: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(8000);
            if sf2_path.is_null() {
                return 0;
            }
            let sf2_str = CStr::from_ptr(sf2_path).to_str().unwrap_or("");
            if sf2_str.trim().is_empty() {
                return 0;
            }
            let progs_slice: &[i32] = if num_progs == 0 {
                &[]
            } else {
                match slice_from_raw_checked(progs, num_progs) {
                    Some(s) => s,
                    None => return 0,
                }
            };
            if out_buf.is_null() || out_len == 0 {
                if load_soundfont_cached(sf2_str).is_err() {
                    return 0;
                }
                return sanitize_probe_durations(gate_sec, total_sec, sr).0;
            }
            let req = ProbeRenderRequest {
                sf2_path: sf2_str,
                progs: progs_slice,
                midi_pitch,
                gate_sec,
                total_sec,
                sample_rate: sr,
                is_perc: is_perc != 0,
                velocity,
                cc7,
                cc11,
                normalize_peak: false,
            };
            match render_sf2_probe(&req) {
                Ok(wav) => write_f32_out(&wav, out_buf, out_len),
                Err(_) => 0,
            }
        }),
    )
}

/// Multi-layer SF2 combo probe: renders each `Sf2MixLayer` (bank, prog, gain, transpose) on an
/// isolated synthesizer instance, sums with layer weights, and peak-normalizes. Falls back to a
/// weighted deterministic synthetic probe if `sf2_path` is null/empty or fails to load.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
///
/// # Safety
///
/// - `sf2_path`, if non-null, must point to a valid NUL-terminated C string.
/// - `layers`, if `num_layers > 0`, must be valid for reading `num_layers` `Sf2MixLayer` values.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_combo_probe(
    sf2_path: *const c_char,
    layers: *const Sf2MixLayer,
    num_layers: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    velocity: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(8000);
            if out_buf.is_null() || out_len == 0 {
                return sanitize_probe_durations(gate_sec, total_sec, sr).0;
            }

            let layers_slice: &[Sf2MixLayer] = if num_layers == 0 {
                &[]
            } else {
                match slice_from_raw_checked(layers, num_layers) {
                    Some(s) => s,
                    None => return 0,
                }
            };

            let sf2_str = if sf2_path.is_null() {
                ""
            } else {
                CStr::from_ptr(sf2_path).to_str().unwrap_or("")
            };

            let fallback_combo = || {
                let (total_samples, _) = sanitize_probe_durations(gate_sec, total_sec, sr);
                let mut acc = vec![0.0f32; total_samples];
                if layers_slice.is_empty() {
                    acc = render_fallback_probe(
                        &[0],
                        midi_pitch,
                        gate_sec,
                        total_sec,
                        sample_rate,
                        false,
                    );
                } else {
                    for layer in layers_slice {
                        let gain = if layer.gain.is_finite() {
                            layer.gain.max(0.0)
                        } else {
                            0.0
                        };
                        if gain <= 0.0 {
                            continue;
                        }
                        let prog = layer.prog.clamp(0, 127);
                        let pitch = midi_pitch.saturating_add(layer.transpose).clamp(0, 127);
                        let is_perc = layer.bank == 128;
                        let part = render_fallback_probe(
                            &[prog],
                            pitch,
                            gate_sec,
                            total_sec,
                            sample_rate,
                            is_perc,
                        );
                        let n = acc.len().min(part.len());
                        for i in 0..n {
                            acc[i] += part[i] * gain;
                        }
                    }
                    let target_peak = if velocity == 96 {
                        0.85
                    } else {
                        let vgain = ((velocity.clamp(1, 127) as f32) / 96.0)
                            .powi(2)
                            .clamp(0.05, 1.35);
                        (0.85 * vgain).min(0.99)
                    };
                    let peak = acc.iter().fold(0.0f32, |m, &s| m.max(s.abs()));
                    if peak > 1e-5 {
                        let scale = target_peak / peak;
                        for s in &mut acc {
                            *s *= scale;
                        }
                    }
                }
                if layers_slice.is_empty() && velocity != 96 {
                    let vgain = ((velocity.clamp(1, 127) as f32) / 96.0)
                        .powi(2)
                        .clamp(0.05, 1.35);
                    let target_peak = (0.85 * vgain).min(0.99);
                    let scale = target_peak / 0.85;
                    for s in &mut acc {
                        *s = (*s * scale).clamp(-0.99, 0.99);
                    }
                }
                acc
            };

            let wav = if !sf2_str.trim().is_empty() {
                match render_sf2_combo_probe(&ComboProbeRenderRequest {
                    sf2_path: sf2_str,
                    layers: layers_slice,
                    midi_pitch,
                    gate_sec,
                    total_sec,
                    sample_rate,
                    velocity,
                }) {
                    Ok(w) => w,
                    Err(_) => fallback_combo(),
                }
            } else {
                fallback_combo()
            };

            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Queries a deterministic FNV-1a hash of a bank-128 percussion kit note's SF2 sample/zone data.
/// Returns `0` when the preset/note is missing or `sf2_path` cannot be loaded.
///
/// # Safety
///
/// - `sf2_path`, if non-null, must point to a valid NUL-terminated C string.
#[no_mangle]
pub unsafe extern "C" fn chipforge_get_sf2_drum_note_hash(
    sf2_path: *const c_char,
    kit_prog: i32,
    midi_note: i32,
) -> u64 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if sf2_path.is_null() {
                return 0;
            }
            let Ok(sf2_str) = CStr::from_ptr(sf2_path).to_str() else {
                return 0;
            };
            get_sf2_drum_note_hash(sf2_str, kit_prog, midi_note).unwrap_or(0)
        }),
    )
}

/// Queries the playable MIDI key range `(min_key, max_key)` for a bank-0 GM program in `sf2_path`.
/// Returns `1` on success (writing `*out_min_key` and `*out_max_key`), or `0` on failure.
///
/// # Safety
///
/// - `sf2_path`, if non-null, must point to a valid NUL-terminated C string.
/// - `out_min_key` and `out_max_key` must be non-null, aligned, and valid for writing one `i32`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_get_sf2_program_keyrange(
    sf2_path: *const c_char,
    gm_program: i32,
    out_min_key: *mut i32,
    out_max_key: *mut i32,
) -> i32 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if sf2_path.is_null() {
                return 0;
            }
            let Some(min_out) = ptr_mut_checked(out_min_key) else {
                return 0;
            };
            let Some(max_out) = ptr_mut_checked(out_max_key) else {
                return 0;
            };
            let Ok(sf2_str) = CStr::from_ptr(sf2_path).to_str() else {
                return 0;
            };
            match get_sf2_program_keyrange(sf2_str, gm_program) {
                Ok((min_key, max_key)) => {
                    *min_out = min_key;
                    *max_out = max_key;
                    1
                }
                Err(_) => 0,
            }
        }),
    )
}
