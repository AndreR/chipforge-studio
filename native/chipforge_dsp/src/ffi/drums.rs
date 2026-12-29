use super::{ffi_guard, ptr_mut_checked, ptr_ref_checked, slice_from_raw_checked};
use crate::autotune::NoteSample;
use crate::drums::{
    optimize_drum_all_tiers_ex, optimize_drum_cross_sid_2v, optimize_drum_patch_ex,
    Drum2SidResult, Drum3SidResult,
};
use crate::sid_model::{FilterSpec, SidGenome};
use std::panic::AssertUnwindSafe;

/// Optimizes a single SID percussion patch (when `enable_filter != 0`, includes per-drum HP/BP/LP
/// filter co-tuning, RingMod/Hard-Sync partials, 4x anti-aliased rendering, and dynamic tail length)
/// against `ref_wav`. Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wav` must be valid for reading `ref_len` `f32` elements.
/// - `sample`, `seed_genome`, and `out_genome` must be non-null, aligned, and valid for reads/writes.
/// - Optional output pointers (`out_filter`, `out_init_loss`, `out_best_loss`), when non-null, must
///   be aligned and valid for writing a single value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    seed_genome: *const SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_filter: u8,
    out_genome: *mut SidGenome,
    out_filter: *mut FilterSpec,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(samp) = ptr_ref_checked(sample) else {
                return -1;
            };
            let Some(seed_g) = ptr_ref_checked(seed_genome) else {
                return -1;
            };
            let Some(out_g) = ptr_mut_checked(out_genome) else {
                return -1;
            };
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };

            let (best_g, best_f, init_l, best_l) = optimize_drum_patch_ex(
                wav_slice,
                samp,
                seed_g,
                iterations,
                task_seed,
                sample_rate,
                is_6581 != 0,
                multispeed,
                enable_filter != 0,
            );
            *out_g = best_g;
            if let Some(out_f) = ptr_mut_checked(out_filter) {
                *out_f = best_f;
            }
            if let Some(out_il) = ptr_mut_checked(out_init_loss) {
                *out_il = init_l;
            }
            if let Some(out_bl) = ptr_mut_checked(out_best_loss) {
                *out_bl = best_l;
            }
            0
        }),
    )
}

/// Optimizes a 2-SID percussion patch (Layer 1 = best 1v `(g1, f1)` at vol 15, Layer 2 =
/// independent 2nd SID `(g2, f2)` at 4-bit `$D418` `vol2` in `1..=15`).
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wav` must be valid for reading `ref_len` `f32` elements.
/// - `sample`, `seed_genome`, and `out_result` must be non-null, aligned, and valid for reads/writes.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_2sid_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    seed_genome: *const SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    out_result: *mut Drum2SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(samp) = ptr_ref_checked(sample) else {
                return -1;
            };
            let Some(seed_g) = ptr_ref_checked(seed_genome) else {
                return -1;
            };
            let Some(out_res) = ptr_mut_checked(out_result) else {
                return -1;
            };
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            *out_res = optimize_drum_cross_sid_2v(
                wav_slice,
                samp,
                seed_g,
                iterations,
                task_seed,
                sample_rate,
                is_6581 != 0,
                multispeed,
            );
            0
        }),
    )
}

/// Unified single-call drum optimizer solving all requested tiers (`Dry 1V`, `Filtered 1V`,
/// `Cross-SID 2V`, `Same-Chip 2V`, `Same-Chip 3V`, and `Cross-SID 3V`) without duplicate
/// `ref_feat` extraction or redundant Stage 1-6 1V re-optimizations. Returns `0` on success,
/// `-1` on invalid args.
///
/// # Safety
///
/// - `ref_wav` must be valid for reading `ref_len` `f32` elements.
/// - `seed_genome`, if non-null, must be aligned and valid for reading one `SidGenome`.
/// - Any non-null output pointer (`out_dry_genome`, `out_dry_loss`, `out_2sid_res`,
///   `out_same_chip_res`, `out_same_chip_3v_res`, `out_3sid_res`) must be aligned and valid
///   for writing one value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_all_tiers_ex(
    ref_wav: *const f32,
    ref_len: usize,
    gate_sec: f32,
    midi_pitch: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    iterations: u32,
    task_seed: u64,
    enable_cross_sid: u8,
    enable_same_chip_mv: u8,
    enable_3sid: u8,
    seed_genome: *const SidGenome,
    out_dry_genome: *mut SidGenome,
    out_dry_loss: *mut f32,
    out_2sid_res: *mut Drum2SidResult,
    out_same_chip_res: *mut Drum2SidResult,
    out_same_chip_3v_res: *mut Drum3SidResult,
    out_3sid_res: *mut Drum3SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            let seed = ptr_ref_checked(seed_genome).copied().unwrap_or_default();
            let all = optimize_drum_all_tiers_ex(
                wav_slice,
                gate_sec,
                midi_pitch,
                sample_rate,
                is_6581 != 0,
                multispeed,
                iterations,
                task_seed,
                enable_cross_sid != 0,
                enable_same_chip_mv != 0,
                enable_3sid != 0,
                &seed,
            );
            if let Some(out_dg) = ptr_mut_checked(out_dry_genome) {
                *out_dg = all.dry_genome;
            }
            if let Some(out_dl) = ptr_mut_checked(out_dry_loss) {
                *out_dl = all.dry_loss;
            }
            if let Some(out_r2) = ptr_mut_checked(out_2sid_res) {
                *out_r2 = all.cross_2v;
            }
            if let Some(out_sc) = ptr_mut_checked(out_same_chip_res) {
                *out_sc = all.same_chip_2v;
            }
            if let Some(out_sc3) = ptr_mut_checked(out_same_chip_3v_res) {
                *out_sc3 = all.same_chip_3v;
            }
            if let Some(out_r3) = ptr_mut_checked(out_3sid_res) {
                *out_r3 = all.cross_3v;
            }
            0
        }),
    )
}
