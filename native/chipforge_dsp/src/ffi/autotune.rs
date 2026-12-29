use super::{
    decode_search_options, ffi_guard, prepare_trimmed_refs, prepare_trimmed_refs_from_slices,
    ptr_mut_checked, ptr_ref_checked, slice_from_raw_checked, slice_from_raw_mut_checked,
};
use crate::autotune::{
    self, eval_cross_matrix_buckets_ms_ex, eval_filter_grid_parallel,
    optimize_instrument_multi_seed_pairs_with_48k_polish, optimize_instrument_sa,
    optimize_instrument_sa_multi_seed_with_48k_polish, optimize_instrument_sa_with_48k_polish,
    optimize_melodic_same_chip_ex, polish_ringmod_seeds_ex, refine_cross_sid_mod_variants_ex,
    refine_cross_sid_variants_with_buckets_and_48k_polish, refine_filtered_1v_with_48k_polish,
    refine_instrument_variants_with_48k_polish, refine_legato_retrigger, CrossSidVariantsResult,
    DiscoverMultiHit, InstrumentSaConfig, InstrumentVariantsResult, LegatoRetriggerConfig,
    NoteSample, SearchOptions,
};
use crate::loss::AudioFeatures;
use crate::sid_model::{apply_filter_keytrack, FastGt2SidRenderer, FilterSpec, SidGenome};
use rayon::prelude::*;
use std::panic::AssertUnwindSafe;

/// Optimizes an instrument `SidGenome` using coarse sweep + multi-restart Simulated Annealing + polish.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` items, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `seed_genome` and `out_best_genome` must be non-null, aligned, and valid for reads/writes.
/// - Optional pointers (`section_filter`, `out_init_loss`, `out_best_loss`), if non-null, must be
///   aligned and valid for reading/writing one value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genome: *const SidGenome,
    section_filter: *const FilterSpec,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    out_best_genome: *mut SidGenome,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(seed_g) = ptr_ref_checked(seed_genome) else {
                return -1;
            };
            let Some(out_g) = ptr_mut_checked(out_best_genome) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let f_opt = ptr_ref_checked(section_filter);

            let Some((_trimmed, ref_feats)) =
                prepare_trimmed_refs(ref_wavs, ref_lens, samp_slice, sample_rate, false)
            else {
                return -1;
            };

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (init_l, best_l, best_g) = optimize_instrument_sa(
                samp_slice,
                &ref_feats,
                seed_g,
                f_opt,
                InstrumentSaConfig {
                    iterations: iterations as usize,
                    task_seed,
                    voices_mode,
                    multispeed,
                    brightness,
                },
                &renderer,
            );
            *out_g = best_g;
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

/// Extended version of `chipforge_optimize_instrument` accepting `SearchOptions` (null => defaults).
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` items, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `seed_genome` and `out_best_genome` must be non-null, aligned, and valid for reads/writes.
/// - Optional pointers (`section_filter`, `out_init_loss`, `out_best_loss`, `opts`), if non-null,
///   must be aligned and valid for reading/writing one value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genome: *const SidGenome,
    section_filter: *const FilterSpec,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    out_best_genome: *mut SidGenome,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
    opts: *const SearchOptions,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(seed_g) = ptr_ref_checked(seed_genome) else {
                return -1;
            };
            let Some(out_g) = ptr_mut_checked(out_best_genome) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let f_opt = ptr_ref_checked(section_filter);
            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let (init_l, best_l, best_g) = optimize_instrument_sa_with_48k_polish(
                &trimmed_refs,
                samp_slice,
                &ref_feats_full,
                seed_g,
                f_opt,
                iterations as usize,
                task_seed,
                voices_mode,
                sample_rate,
                is_6581 != 0,
                multispeed,
                brightness,
                &search_opts,
            );
            *out_g = best_g;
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

/// Unified multi-seed + optional Compact-2 / Compact-4 optimizing entry point.
/// Evaluates `seed_genomes[0..num_seeds.min(8)]` in a single search pass and optionally outputs
/// 1-shot All-Axis polished `compact2` (`wt_len <= 2`) and `compact4` (`wt_len <= 4`) genomes.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` items, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `seed_genomes` must be valid for reading `num_seeds.min(8)` `SidGenome` values.
/// - `out_best_genome` must be non-null, aligned, and valid for writing one `SidGenome`.
/// - Any non-null optional pointer (`section_filter`, `opts`, `out_init_loss`, `out_best_loss`,
///   `out_compact2_*`, `out_compact4_*`) must be aligned and valid for reading/writing one value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument_multi_seed_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genomes: *const SidGenome,
    num_seeds: usize,
    section_filter: *const FilterSpec,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_best_genome: *mut SidGenome,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
    out_compact2_genome: *mut SidGenome,
    out_compact2_loss: *mut f32,
    out_compact4_genome: *mut SidGenome,
    out_compact4_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_seeds == 0 {
                return -1;
            }
            let Some(out_g) = ptr_mut_checked(out_best_genome) else {
                return -1;
            };
            let Some(raw_seeds) = slice_from_raw_checked(seed_genomes, num_seeds.min(8)) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let f_opt = ptr_ref_checked(section_filter);
            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let want_compact = !out_compact2_genome.is_null()
                || !out_compact2_loss.is_null()
                || !out_compact4_genome.is_null()
                || !out_compact4_loss.is_null();

            let (init_l, best_l, best_g, compact2_opt, compact4_opt) =
                optimize_instrument_sa_multi_seed_with_48k_polish(
                    &trimmed_refs,
                    samp_slice,
                    &ref_feats_full,
                    raw_seeds,
                    f_opt,
                    iterations as usize,
                    task_seed,
                    voices_mode,
                    sample_rate,
                    is_6581 != 0,
                    multispeed,
                    brightness,
                    &search_opts,
                    want_compact,
                );

            *out_g = best_g;
            if let Some(out_il) = ptr_mut_checked(out_init_loss) {
                *out_il = init_l;
            }
            if let Some(out_bl) = ptr_mut_checked(out_best_loss) {
                *out_bl = best_l;
            }
            let (c2_l, c2_g) = compact2_opt.unwrap_or((best_l, best_g));
            if let Some(out_c2g) = ptr_mut_checked(out_compact2_genome) {
                *out_c2g = c2_g;
            }
            if let Some(out_c2l) = ptr_mut_checked(out_compact2_loss) {
                *out_c2l = c2_l;
            }
            let (c4_l, c4_g) = compact4_opt.unwrap_or((best_l, best_g));
            if let Some(out_c4g) = ptr_mut_checked(out_compact4_genome) {
                *out_c4g = c4_g;
            }
            if let Some(out_c4l) = ptr_mut_checked(out_compact4_loss) {
                *out_c4l = c4_l;
            }
            0
        }),
    )
}

/// Heterogeneous `(SidGenome, FilterSpec)` multi-seed SA funnel optimization entry point.
/// Evaluates `seed_genomes[0..num_seeds]` paired with `seed_filters[0..num_seeds]` in a single
/// lockstep SA funnel and polishes the winning pair against its winning `FilterSpec`.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` items, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `seed_genomes` and `seed_filters` must each be valid for reading `num_seeds` elements.
/// - `out_best_genome` and `out_best_filter` must be non-null and valid for writing one value.
/// - Optional `opts` and `out_best_loss`, if non-null, must be valid for reading/writing one value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument_multi_seed_pairs_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genomes: *const SidGenome,
    seed_filters: *const FilterSpec,
    num_seeds: usize,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_best_genome: *mut SidGenome,
    out_best_filter: *mut FilterSpec,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_seeds == 0
                || num_seeds > 64
                || num_samples == 0
                || num_samples > 64
                || sample_rate == 0
                || !brightness.is_finite()
            {
                return -1;
            }
            let Some(out_g) = ptr_mut_checked(out_best_genome) else {
                return -1;
            };
            let Some(out_f) = ptr_mut_checked(out_best_filter) else {
                return -1;
            };
            if !out_best_loss.is_null() && ptr_ref_checked(out_best_loss).is_none() {
                return -1;
            }
            let Some(gen_slice) = slice_from_raw_checked(seed_genomes, num_seeds) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(seed_filters, num_seeds) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let mut pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(num_seeds);
            for i in 0..num_seeds {
                let f = if filt_slice[i].filt_enabled != 0 {
                    filt_slice[i]
                } else {
                    FilterSpec::default()
                };
                pairs.push((gen_slice[i], f));
            }

            let (best_g, best_f, best_l) = optimize_instrument_multi_seed_pairs_with_48k_polish(
                &pairs,
                &trimmed_refs,
                samp_slice,
                &ref_feats_full,
                iterations as usize,
                task_seed,
                voices_mode,
                sample_rate,
                is_6581 != 0,
                multispeed,
                brightness,
                &search_opts,
            );

            *out_g = best_g;
            *out_f = if best_f.filt_enabled != 0 {
                best_f
            } else {
                FilterSpec::default()
            };
            if let Some(out_bl) = ptr_mut_checked(out_best_loss) {
                *out_bl = best_l;
            }
            0
        }),
    )
}

/// Polishes candidate RingMod/Hard-Sync `(SidGenome, FilterSpec)` seed pairs.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` items, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `seed_genomes` and `seed_filters` must each be valid for reading `num_seeds` elements.
/// - `out_best_genome` and `out_best_filter` must be non-null and valid for writing one value.
/// - Optional `opts` and `out_best_loss`, if non-null, must be valid for reading/writing one value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_polish_ringmod_seeds_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genomes: *const SidGenome,
    seed_filters: *const FilterSpec,
    num_seeds: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_best_genome: *mut SidGenome,
    out_best_filter: *mut FilterSpec,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_seeds == 0
                || num_seeds > 64
                || num_samples == 0
                || num_samples > 64
                || sample_rate == 0
                || !brightness.is_finite()
            {
                return -1;
            }
            let Some(out_g) = ptr_mut_checked(out_best_genome) else {
                return -1;
            };
            let Some(out_f) = ptr_mut_checked(out_best_filter) else {
                return -1;
            };
            if !out_best_loss.is_null() && ptr_ref_checked(out_best_loss).is_none() {
                return -1;
            }
            let Some(gen_slice) = slice_from_raw_checked(seed_genomes, num_seeds) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(seed_filters, num_seeds) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((_trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let mut pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(num_seeds);
            for i in 0..num_seeds {
                let f = if filt_slice[i].filt_enabled != 0 {
                    filt_slice[i]
                } else {
                    FilterSpec::default()
                };
                pairs.push((gen_slice[i], f));
            }

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            if let Some((best_g, best_f, best_l)) = polish_ringmod_seeds_ex(
                &pairs,
                samp_slice,
                &ref_feats_full,
                multispeed,
                brightness,
                &renderer,
                &search_opts,
            ) {
                *out_g = best_g;
                *out_f = if best_f.filt_enabled != 0 {
                    best_f
                } else {
                    FilterSpec::default()
                };
                if let Some(out_bl) = ptr_mut_checked(out_best_loss) {
                    *out_bl = best_l;
                }
            } else {
                *out_g = pairs[0].0;
                *out_f = FilterSpec::default();
                if let Some(out_bl) = ptr_mut_checked(out_best_loss) {
                    *out_bl = f32::INFINITY;
                }
            }
            0
        }),
    )
}

/// Evaluates and co-tunes per-instrument `preferred_filter` + optional `2v`/`3v` multi-voice
/// variants (including 2-voice Ringmod/Sync `0x15`/`0x55`/`0x13`/`0x53` and 2v/3v detuned ensemble)
/// starting from an already-tuned `dry_winner` genome. Returns `0` on success, `-1` on invalid args.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` items, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `dry_winner` and `out_result` must be non-null, aligned, and valid for reading/writing one value.
/// - `opts`, if non-null, must be aligned and valid for reading one `SearchOptions`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_instrument_variants_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    dry_winner: *const SidGenome,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_result: *mut InstrumentVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(dry_g) = ptr_ref_checked(dry_winner) else {
                return -1;
            };
            let Some(out_res) = ptr_mut_checked(out_result) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            *out_res = refine_instrument_variants_with_48k_polish(
                dry_g,
                &trimmed_refs,
                samp_slice,
                &ref_feats_full,
                sample_rate,
                is_6581 != 0,
                multispeed,
                brightness,
                &search_opts,
            );
            0
        }),
    )
}

/// Fast Filtered-1V refinement FFI (runs ONLY Filtered-1V filter-grid screening + Top-2 polish
/// and joint SA at 24 kHz half-rate when enabled, then re-scores at full `sample_rate` with 4x AA).
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `base_g1`, `out_filt_genome`, `out_filt_spec`, `out_filt_loss`, and `out_has_filtered` must
///   be non-null, aligned, and valid for reading/writing one value.
/// - `ref_wav_ptrs`, `ref_wav_lens`, and `samples` must be valid for reading `num_samples` items,
///   with each `ref_wav_ptrs[i]` valid for reading `ref_wav_lens[i]` `f32` samples.
/// - `opts`, if non-null, must be aligned and valid for reading one `SearchOptions`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_filtered_1v_ex(
    base_g1: *const SidGenome,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_filt_genome: *mut SidGenome,
    out_filt_spec: *mut FilterSpec,
    out_filt_loss: *mut f32,
    out_has_filtered: *mut u8,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(dry_g) = ptr_ref_checked(base_g1) else {
                return -1;
            };
            let Some(out_fg) = ptr_mut_checked(out_filt_genome) else {
                return -1;
            };
            let Some(out_fs) = ptr_mut_checked(out_filt_spec) else {
                return -1;
            };
            let Some(out_fl) = ptr_mut_checked(out_filt_loss) else {
                return -1;
            };
            let Some(out_hf) = ptr_mut_checked(out_has_filtered) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            *out_fg = *dry_g;
            *out_fs = FilterSpec::default();
            *out_fl = f32::INFINITY;
            *out_hf = 0;

            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                ref_wav_ptrs,
                ref_wav_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let (has_f, fg, ff, fl) = refine_filtered_1v_with_48k_polish(
                dry_g,
                &trimmed_refs,
                samp_slice,
                &ref_feats_full,
                sample_rate,
                is_6581 != 0,
                multispeed,
                brightness,
                &search_opts,
            );
            if has_f {
                *out_fg = fg;
                *out_fs = ff;
                *out_fl = fl;
                *out_hf = 1;
            }
            0
        }),
    )
}

/// Optimizes `CrossSid4v` (2 SIDs, RingMod/Sync + 1V) and `CrossSid6v` (3 SIDs) melodic tiers.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `in_cross`, `rm_2v_genome`, `rm_2v_filter`, and `out_res` must be non-null and valid for
///   reading/writing one value.
/// - `ref_wav_ptrs`, `ref_wav_lens`, and `samples` must be valid for reading `num_samples` items,
///   with each `ref_wav_ptrs[i]` valid for reading `ref_wav_lens[i]` `f32` samples.
/// - `opts`, if non-null, must be aligned and valid for reading one `SearchOptions`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_cross_sid_mod_variants_ex(
    in_cross: *const CrossSidVariantsResult,
    base_1v_loss: f32,
    rm_2v_genome: *const SidGenome,
    rm_2v_filter: *const FilterSpec,
    rm_2v_loss: f32,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(in_c) = ptr_ref_checked(in_cross) else {
                return -1;
            };
            let Some(rm_g) = ptr_ref_checked(rm_2v_genome) else {
                return -1;
            };
            let Some(rm_f) = ptr_ref_checked(rm_2v_filter) else {
                return -1;
            };
            let Some(out_r) = ptr_mut_checked(out_res) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                ref_wav_ptrs,
                ref_wav_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            *out_r = refine_cross_sid_mod_variants_ex(
                in_c,
                base_1v_loss,
                rm_g,
                rm_f,
                rm_2v_loss,
                samp_slice,
                &ref_feats,
                multispeed,
                brightness,
                &renderer,
                &search_opts,
            );
            0
        }),
    )
}

/// Optimizes independent Single-SID `SameChip2v` & `SameChip3v` melodic tiers (#16)
/// with per-Voice `$D417` filter routing on top of a `CrossSidVariantsResult`.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `in_cross` and `out_res` must be non-null, aligned, and valid for reading/writing one value.
/// - When `has_rm_2v != 0`, non-null `rm_2v_genome`/`rm_2v_filter` must be valid to read.
/// - `ref_wav_ptrs`, `ref_wav_lens`, and `samples` must be valid for reading `num_samples` items,
///   with each `ref_wav_ptrs[i]` valid for reading `ref_wav_lens[i]` `f32` samples.
/// - `opts`, if non-null, must be aligned and valid for reading one `SearchOptions`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_melodic_same_chip_ex(
    in_cross: *const CrossSidVariantsResult,
    base_1v_loss: f32,
    has_rm_2v: u8,
    rm_2v_genome: *const SidGenome,
    rm_2v_filter: *const FilterSpec,
    rm_2v_loss: f32,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(in_c) = ptr_ref_checked(in_cross) else {
                return -1;
            };
            let Some(out_r) = ptr_mut_checked(out_res) else {
                return -1;
            };
            let rm_seed = if has_rm_2v != 0 {
                match (ptr_ref_checked(rm_2v_genome), ptr_ref_checked(rm_2v_filter)) {
                    (Some(g), Some(f)) => Some((g, f, rm_2v_loss)),
                    _ => None,
                }
            } else {
                None
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                ref_wav_ptrs,
                ref_wav_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            *out_r = optimize_melodic_same_chip_ex(
                in_c,
                base_1v_loss,
                samp_slice,
                &ref_feats,
                multispeed,
                brightness,
                &renderer,
                &search_opts,
                rm_seed,
            );
            0
        }),
    )
}

/// Refines Cross-SID 2V/3V variants seeded with extra discovered 1V and multi-voice bucket hits.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `base_g1` and `out_res` must be non-null, aligned, and valid for reading/writing one value.
/// - `ref_wav_ptrs`, `ref_wav_lens`, and `samples` must be valid for reading `num_samples` items,
///   with each `ref_wav_ptrs[i]` valid for reading `ref_wav_lens[i]` `f32` samples.
/// - When `extra_1v_count > 0`, `extra_1v_genomes` and `extra_1v_filters` must be valid for reading
///   `extra_1v_count` items; when `extra_multi_count > 0`, `extra_multi_hits` must be valid for
///   reading `extra_multi_count` items.
/// - Optional `base_f1` and `opts`, if non-null, must be valid for reading one value.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_cross_sid_variants_with_buckets_ex(
    base_g1: *const SidGenome,
    base_f1: *const FilterSpec,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    extra_1v_genomes: *const SidGenome,
    extra_1v_filters: *const FilterSpec,
    extra_1v_count: usize,
    extra_multi_hits: *const DiscoverMultiHit,
    extra_multi_count: usize,
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(g1) = ptr_ref_checked(base_g1) else {
                return -1;
            };
            let Some(out_r) = ptr_mut_checked(out_res) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            if extra_1v_count > 4096 || extra_multi_count > 4096 {
                return -1;
            }

            let mut extra_1v = Vec::new();
            if extra_1v_count > 0 {
                let Some(gs) = slice_from_raw_checked(extra_1v_genomes, extra_1v_count) else {
                    return -1;
                };
                let Some(fs) = slice_from_raw_checked(extra_1v_filters, extra_1v_count) else {
                    return -1;
                };
                extra_1v.reserve(extra_1v_count);
                for i in 0..extra_1v_count {
                    extra_1v.push((gs[i], fs[i]));
                }
            }

            let mut extra_2v = Vec::new();
            let mut extra_3v = Vec::new();
            if extra_multi_count > 0 {
                let Some(ms) = slice_from_raw_checked(extra_multi_hits, extra_multi_count) else {
                    return -1;
                };
                for m in ms {
                    if m.voices == 2 {
                        extra_2v.push((m.g1, m.f1, m.g2, m.f2, m.vol2));
                    } else if m.voices == 3 {
                        extra_3v.push((m.g1, m.f1, m.g2, m.f2, m.g3, m.f3, m.vol2, m.vol3));
                    }
                }
            }

            let Some(search_opts) = decode_search_options(opts) else {
                return -1;
            };
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                ref_wav_ptrs,
                ref_wav_lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let f1 = ptr_ref_checked(base_f1).copied().unwrap_or_default();
            *out_r = refine_cross_sid_variants_with_buckets_and_48k_polish(
                g1,
                &f1,
                &trimmed_refs,
                samp_slice,
                &ref_feats_full,
                sample_rate,
                is_6581 != 0,
                multispeed,
                brightness,
                &search_opts,
                &extra_1v,
                &extra_2v,
                &extra_3v,
            );
            0
        }),
    )
}

/// Evaluates `N` (`num_tiers`) single- or multi-layer `(SidGenome, FilterSpec, detune_cents, layer_vol)`
/// tiers against `M` (`num_targets`) target `(ref_wavs, samples)` sets in one FFI call using
/// GPU-native scalar loss batching for 1-layer 1V tiers and Rayon parallelism for multi-layer/ensemble tiers.
/// Output `out_losses` has row-major length `num_tiers * num_targets` (`out_losses[tier * num_targets + target]`),
/// with `-1.0` marking any invalid tier/target entry. Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `target_num_samples` and optional `target_brightness` must be valid for reading `num_targets` items.
/// - `target_ref_wavs`, `target_ref_lens`, and `target_samples` must be valid for reading the summed
///   `total_target_samples` entries, with each `target_ref_wavs[i]` valid for `target_ref_lens[i]` `f32`s.
/// - `tier_layer_counts` and optional `tier_voices_modes` must be valid for reading `num_tiers` items.
/// - `tier_genomes` and optional `tier_filters`, `tier_detunes_cents`, `tier_layer_vols` must be valid
///   for reading `num_tiers * 3` items.
/// - `out_losses` must be valid for writing `num_tiers * num_targets` `f32` values.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_cross_matrix_batch_ex(
    target_ref_wavs: *const *const f32,
    target_ref_lens: *const usize,
    target_samples: *const NoteSample,
    target_num_samples: *const usize,
    target_brightness: *const f32,
    num_targets: usize,
    tier_layer_counts: *const u8,
    tier_genomes: *const SidGenome,
    tier_filters: *const FilterSpec,
    tier_detunes_cents: *const f32,
    tier_layer_vols: *const u8,
    tier_voices_modes: *const i32,
    num_tiers: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
    out_losses: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_targets == 0 || num_tiers == 0 {
                return -1;
            }
            let Some(t_counts) = slice_from_raw_checked(target_num_samples, num_targets) else {
                return -1;
            };
            let total_target_samples: usize =
                match t_counts.iter().try_fold(0usize, |acc, &c| acc.checked_add(c)) {
                    Some(tot) if tot > 0 => tot,
                    _ => return -1,
                };
            let Some(all_wav_ptrs) = slice_from_raw_checked(target_ref_wavs, total_target_samples)
            else {
                return -1;
            };
            let Some(all_lens) = slice_from_raw_checked(target_ref_lens, total_target_samples)
            else {
                return -1;
            };
            let Some(all_samples) = slice_from_raw_checked(target_samples, total_target_samples)
            else {
                return -1;
            };
            let bright_slice = slice_from_raw_checked(target_brightness, num_targets);

            let Some(l_counts) = slice_from_raw_checked(tier_layer_counts, num_tiers) else {
                return -1;
            };
            let Some(tier_slots) = num_tiers.checked_mul(3) else {
                return -1;
            };
            let Some(t_genomes) = slice_from_raw_checked(tier_genomes, tier_slots) else {
                return -1;
            };
            let t_filters = slice_from_raw_checked(tier_filters, tier_slots);
            let t_detunes = slice_from_raw_checked(tier_detunes_cents, tier_slots);
            let t_vols = slice_from_raw_checked(tier_layer_vols, tier_slots);
            let t_vms = slice_from_raw_checked(tier_voices_modes, num_tiers);

            let Some(out_len) = num_tiers.checked_mul(num_targets) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_losses, out_len) else {
                return -1;
            };
            out_slice.fill(-1.0);

            type TargetSampleSlice<'a> = (&'a [NoteSample], Vec<&'a [f32]>, f32);
            let mut target_slices: Vec<Option<TargetSampleSlice<'_>>> =
                Vec::with_capacity(num_targets);
            let mut offset = 0usize;
            for (m_idx, &cnt) in t_counts.iter().enumerate() {
                if cnt == 0 {
                    target_slices.push(None);
                    continue;
                }
                let samp_sub = &all_samples[offset..offset + cnt];
                let wav_sub = &all_wav_ptrs[offset..offset + cnt];
                let len_sub = &all_lens[offset..offset + cnt];
                offset += cnt;
                let b_val = bright_slice.map_or(0.25, |bs| bs[m_idx]);
                let mut raw_wavs = Vec::with_capacity(cnt);
                let mut valid = true;
                for i in 0..cnt {
                    if let Some(ws) = slice_from_raw_checked(wav_sub[i], len_sub[i]) {
                        raw_wavs.push(ws);
                    } else {
                        valid = false;
                        break;
                    }
                }
                if valid {
                    target_slices.push(Some((samp_sub, raw_wavs, b_val)));
                } else {
                    target_slices.push(None);
                }
            }

            let align = enable_onset_align != 0;
            type PreparedTarget<'a> = (&'a [NoteSample], Vec<AudioFeatures>, f32);
            let prepared_targets: Vec<Option<PreparedTarget<'_>>> =
                target_slices
                    .into_par_iter()
                    .map(|opt| {
                        let (samp_sub, raw_wavs, b_val) = opt?;
                        let (_, rf) = prepare_trimmed_refs_from_slices(
                            &raw_wavs,
                            samp_sub,
                            sample_rate,
                            align,
                        );
                        Some((samp_sub, rf, b_val))
                    })
                    .collect();

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let aa_decim = enable_aa_decimation != 0;
            let use_par = autotune::use_rayon_parallel();

            type TierSpec<'a> = (Vec<super::LayerTuple<'a>>, i32);
            let all_tier_specs: Vec<TierSpec<'_>> = (0..num_tiers)
                .map(|n_idx| {
                    let lc = l_counts[n_idx] as usize;
                    if lc == 0 || lc > 3 {
                        return (Vec::new(), 1);
                    }
                    let base = n_idx * 3;
                    let vm = t_vms.map_or(1, |v| v[n_idx]);
                    let mut layers = Vec::with_capacity(lc);
                    for k in 0..lc {
                        let idx = base + k;
                        let f_opt = t_filters.map(|fs| &fs[idx]).filter(|f| f.filt_enabled != 0);
                        let det = t_detunes.map_or(0.0, |ds| ds[idx]);
                        let vol = t_vols.map_or(15, |vs| vs[idx]);
                        layers.push((&t_genomes[idx], f_opt, det, vol));
                    }
                    (layers, vm)
                })
                .collect();

            let valid_targets: Vec<(usize, &[NoteSample], &[AudioFeatures], f32)> =
                prepared_targets
                    .iter()
                    .enumerate()
                    .filter_map(|(m_idx, opt)| {
                        opt.as_ref()
                            .map(|(samp_sub, rf, bright)| (m_idx, *samp_sub, rf.as_slice(), *bright))
                    })
                    .collect();

            eval_cross_matrix_buckets_ms_ex(
                &valid_targets,
                num_targets,
                &all_tier_specs,
                multispeed,
                &renderer,
                aa_decim,
                use_par,
                out_slice,
            );
            0
        }),
    )
}

/// Evaluates a grid of `FilterSpec` candidates in parallel using `rayon`.
/// `genomes` may have length `1` (shared across all samples) or `num_samples`.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` items, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `genomes` must be valid for reading `num_genomes` items; `filters` for `num_filters` items.
/// - `out_losses` must be valid for writing `num_filters` `f32` values.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_filter_grid(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    genomes: *const SidGenome,
    num_genomes: usize,
    filters: *const FilterSpec,
    num_filters: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    out_losses: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_genomes != 1 && num_genomes != num_samples {
                return -1;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let Some(gen_slice) = slice_from_raw_checked(genomes, num_genomes) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(filters, num_filters) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_losses, num_filters) else {
                return -1;
            };

            let Some((_trimmed, ref_feats)) =
                prepare_trimmed_refs(ref_wavs, ref_lens, samp_slice, sample_rate, false)
            else {
                return -1;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let losses = eval_filter_grid_parallel(
                samp_slice,
                &ref_feats,
                gen_slice,
                filt_slice,
                voices_mode,
                brightness,
                &renderer,
            );
            if losses.len() != out_slice.len() {
                return -1;
            }
            out_slice.copy_from_slice(&losses);
            0
        }),
    )
}

/// Refines legato retrigger behavior (No-HR `0x81`/`0x82` LFSR-safe `D <= R <= A` vs HR `0x02`)
/// using stateful 3-note sequence synthesis. Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `ref_wav` must be valid for reading `ref_len` `f32` samples.
/// - `sample`, `genome`, and `out_genome` must be non-null, aligned, and valid for reading/writing
///   one value; optional `filter`, if non-null, must be valid for reading one `FilterSpec`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_legato_retrigger(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    genome: *const SidGenome,
    filter: *const FilterSpec,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    out_genome: *mut SidGenome,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(samp) = ptr_ref_checked(sample) else {
                return -1;
            };
            let Some(g) = ptr_ref_checked(genome) else {
                return -1;
            };
            let Some(out_g) = ptr_mut_checked(out_genome) else {
                return -1;
            };
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            let f_opt = ptr_ref_checked(filter);

            *out_g = refine_legato_retrigger(
                wav_slice,
                samp,
                g,
                f_opt,
                LegatoRetriggerConfig {
                    sample_rate,
                    is_6581: is_6581 != 0,
                    multispeed,
                    brightness,
                },
            );
            0
        }),
    )
}

/// Applies pitch-relative filter keytracking to a GT2 cutoff byte using cached 8580/6581 LUTs.
///
/// # Safety
///
/// - Pure value computation; no pointer preconditions.
#[no_mangle]
pub unsafe extern "C" fn chipforge_apply_filter_keytrack(
    cutoff: u8,
    midi_pitch: i32,
    filt_res: u8,
    is_6581: u8,
) -> u8 {
    ffi_guard(
        cutoff,
        AssertUnwindSafe(|| apply_filter_keytrack(cutoff, midi_pitch, filt_res, is_6581 != 0)),
    )
}
