use super::{ffi_guard, slice_from_raw_checked, slice_from_raw_mut_checked};
use crate::autotune::{
    discover_drum_score_batch, discover_greenfield_2v3v_batch, discover_score_batch,
    pack_erb_sig444, trim_preroll_silence, DiscoverBatchConfig, DiscoverMultiHit, DiscoverTargets,
};
use crate::loss::compute_audio_features;
use crate::nn_seed::load_neural_seed_model;
use crate::sid_model::{FilterSpec, SidGenome};
use std::ffi::CStr;
use std::os::raw::c_char;
use std::panic::AssertUnwindSafe;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeDiscoverHit {
    pub target_idx: u32,
    pub score: f32,
    pub patch_hash: u64,
    pub genome: SidGenome,
    pub filter: FilterSpec,
    pub is_ringmod_or_sync: u8,
}

/// Loads a trained neural seed ONNX/binary model from `path_ptr`, capping loaded seeds at `max_seeds`.
///
/// # Safety
///
/// - `path_ptr`, if non-null, must point to a valid NUL-terminated C string.
#[no_mangle]
pub unsafe extern "C" fn chipforge_load_neural_seed_model(
    path_ptr: *const c_char,
    max_seeds: u8,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if path_ptr.is_null() {
                return -1;
            }
            let Ok(path_str) = CStr::from_ptr(path_ptr).to_str() else {
                return -1;
            };
            match load_neural_seed_model(path_str, max_seeds) {
                Ok(k) => k as i32,
                Err(_) => -1,
            }
        }),
    )
}

/// Extracts a 444-float ERB/temporal signature from `wav_ptr[..wav_len]` into `out_sig444`.
///
/// # Safety
///
/// - `wav_ptr` must be valid for reading `wav_len` `f32` samples when `wav_len > 0`.
/// - `out_sig444` must be non-null, aligned, and valid for writing `444` `f32` values.
#[no_mangle]
pub unsafe extern "C" fn chipforge_extract_ref_erb_sig(
    wav_ptr: *const f32,
    wav_len: i32,
    sr: u32,
    midi_pitch: i32,
    gate_sec: f32,
    out_sig444: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if wav_len <= 0 || sr == 0 || !gate_sec.is_finite() {
                return -1;
            }
            let Some(wav) = slice_from_raw_checked(wav_ptr, wav_len as usize) else {
                return -1;
            };
            let Some(out_sig) = slice_from_raw_mut_checked(out_sig444, 444) else {
                return -1;
            };
            let trimmed = trim_preroll_silence(wav, sr);
            let trimmed_samples = wav.len().saturating_sub(trimmed.len());
            let trim_sec = trimmed_samples as f64 / sr as f64;
            let eff_gate = (gate_sec as f64 - trim_sec).max(0.02);
            let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
            let feat = compute_audio_features(trimmed, sr, midi_pitch, Some(eff_gate), peak);
            let sig = pack_erb_sig444(&feat);
            out_sig.copy_from_slice(&sig);
            0
        }),
    )
}

/// Scores a batch of random melodic SID genomes against `num_targets` 444-float signatures.
///
/// # Safety
///
/// - `target_sigs_ptr` must be valid for reading `num_targets * 444` `f32` elements.
/// - `out_hits` must be valid for writing `max_hits` `NativeDiscoverHit` values.
#[no_mangle]
pub unsafe extern "C" fn chipforge_discover_score_batch(
    seed_base: u64,
    batch_count: i32,
    anchor_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sr: u32,
    is_6581: i32,
    multispeed: i32,
    target_sigs_ptr: *const f32,
    num_targets: i32,
    score_threshold: f32,
    out_hits: *mut NativeDiscoverHit,
    max_hits: i32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sr == 0
                || batch_count <= 0
                || batch_count > 1_000_000
                || num_targets <= 0
                || num_targets > 65536
                || max_hits <= 0
                || !score_threshold.is_finite()
                || !gate_sec.is_finite()
                || !total_sec.is_finite()
            {
                return -1;
            }
            let Some(sig_floats) = (num_targets as usize).checked_mul(444) else {
                return -1;
            };
            let Some(sig_slice) = slice_from_raw_checked(target_sigs_ptr, sig_floats) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_hits, max_hits as usize) else {
                return -1;
            };
            let hits = discover_score_batch(
                DiscoverBatchConfig {
                    seed_base,
                    batch_count: batch_count as usize,
                    anchor_pitch,
                    is_drum: false,
                    gate_sec: gate_sec as f64,
                    total_sec: total_sec as f64,
                    sr,
                    is_6581: is_6581 != 0,
                    multispeed,
                },
                DiscoverTargets {
                    sigs_444: sig_slice,
                    num_targets: num_targets as usize,
                    score_threshold,
                    max_hits: out_slice.len(),
                },
            );
            let n = hits.len().min(out_slice.len());
            for (dst, h) in out_slice[..n].iter_mut().zip(hits.into_iter().take(n)) {
                *dst = NativeDiscoverHit {
                    target_idx: h.target_idx,
                    score: h.score,
                    patch_hash: h.patch_hash,
                    genome: h.genome,
                    filter: h.filter,
                    is_ringmod_or_sync: h.is_ringmod_or_sync,
                };
            }
            n as i32
        }),
    )
}

/// Scores a batch of random drum SID genomes against `num_targets` 444-float signatures.
///
/// # Safety
///
/// - `target_sigs_ptr` must be valid for reading `num_targets * 444` `f32` elements.
/// - `out_hits` must be valid for writing `max_hits` `NativeDiscoverHit` values.
#[no_mangle]
pub unsafe extern "C" fn chipforge_discover_drum_score_batch(
    seed_base: u64,
    batch_count: i32,
    sr: u32,
    is_6581: i32,
    multispeed: i32,
    target_sigs_ptr: *const f32,
    num_targets: i32,
    score_threshold: f32,
    out_hits: *mut NativeDiscoverHit,
    max_hits: i32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sr == 0
                || batch_count <= 0
                || batch_count > 1_000_000
                || num_targets <= 0
                || num_targets > 65536
                || max_hits <= 0
                || !score_threshold.is_finite()
            {
                return -1;
            }
            let Some(sig_floats) = (num_targets as usize).checked_mul(444) else {
                return -1;
            };
            let Some(sig_slice) = slice_from_raw_checked(target_sigs_ptr, sig_floats) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_hits, max_hits as usize) else {
                return -1;
            };
            let hits = discover_drum_score_batch(
                DiscoverBatchConfig {
                    seed_base,
                    batch_count: batch_count as usize,
                    anchor_pitch: 48,
                    is_drum: true,
                    gate_sec: 0.14,
                    total_sec: 0.32,
                    sr,
                    is_6581: is_6581 != 0,
                    multispeed,
                },
                DiscoverTargets {
                    sigs_444: sig_slice,
                    num_targets: num_targets as usize,
                    score_threshold,
                    max_hits: out_slice.len(),
                },
            );
            let n = hits.len().min(out_slice.len());
            for (dst, h) in out_slice[..n].iter_mut().zip(hits.into_iter().take(n)) {
                *dst = NativeDiscoverHit {
                    target_idx: h.target_idx,
                    score: h.score,
                    patch_hash: h.patch_hash,
                    genome: h.genome,
                    filter: h.filter,
                    is_ringmod_or_sync: h.is_ringmod_or_sync,
                };
            }
            n as i32
        }),
    )
}

/// Explores 2V/3V greenfield SID combinations seeded from `seed_genomes`/`seed_filters`.
///
/// # Safety
///
/// - When `seed_count > 0`, `seed_genomes` and `seed_filters` must each be valid for reading
///   `seed_count` elements.
/// - `target_sigs_ptr` must be valid for reading `num_targets * 444` `f32` elements.
/// - `out_hits` must be valid for writing `max_hits` `DiscoverMultiHit` values.
#[no_mangle]
pub unsafe extern "C" fn chipforge_discover_greenfield_2v3v_batch(
    seed_genomes: *const SidGenome,
    seed_filters: *const FilterSpec,
    seed_count: usize,
    anchor_pitch: i32,
    is_drum: i32,
    gate_sec: f32,
    total_sec: f32,
    sr: u32,
    is_6581: i32,
    multispeed: i32,
    target_sigs_ptr: *const f32,
    num_targets: i32,
    score_threshold: f32,
    out_hits: *mut DiscoverMultiHit,
    max_hits: i32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sr == 0
                || num_targets <= 0
                || num_targets > 65536
                || max_hits <= 0
                || seed_count > 4096
                || !score_threshold.is_finite()
                || !gate_sec.is_finite()
                || !total_sec.is_finite()
            {
                return -1;
            }
            let Some(sig_floats) = (num_targets as usize).checked_mul(444) else {
                return -1;
            };
            let Some(sig_slice) = slice_from_raw_checked(target_sigs_ptr, sig_floats) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_hits, max_hits as usize) else {
                return -1;
            };

            let mut seeds = Vec::new();
            if seed_count > 0 {
                let Some(gs) = slice_from_raw_checked(seed_genomes, seed_count) else {
                    return -1;
                };
                let Some(fs) = slice_from_raw_checked(seed_filters, seed_count) else {
                    return -1;
                };
                seeds.reserve(seed_count);
                for i in 0..seed_count {
                    seeds.push((gs[i], fs[i]));
                }
            }
            let hits = discover_greenfield_2v3v_batch(
                &seeds,
                DiscoverBatchConfig {
                    seed_base: 0,
                    batch_count: 0,
                    anchor_pitch,
                    is_drum: is_drum != 0,
                    gate_sec: gate_sec as f64,
                    total_sec: total_sec as f64,
                    sr,
                    is_6581: is_6581 != 0,
                    multispeed,
                },
                DiscoverTargets {
                    sigs_444: sig_slice,
                    num_targets: num_targets as usize,
                    score_threshold,
                    max_hits: out_slice.len(),
                },
            );
            let n = hits.len().min(out_slice.len());
            out_slice[..n].copy_from_slice(&hits[..n]);
            n as i32
        }),
    )
}
