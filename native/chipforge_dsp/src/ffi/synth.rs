use super::{
    collect_layer_tuples, collect_sequence_layer_specs, ffi_guard, prepare_trimmed_refs,
    ptr_mut_checked, ptr_ref_checked, slice_from_raw_checked, slice_from_raw_mut_checked,
    write_f32_out,
};
use crate::audio_player::{self, play_audio, stop_audio};
use crate::autotune::{
    self, eval_genome_filter_pairs_ms_ex, eval_single_genome_ms_ex,
    eval_single_genome_ms_ex_with_fine_am, ms_u8, render_cross_sid_mix_exact,
    render_cross_sid_mix_stereo, render_cross_sid_mix_with_peak, EvalGenomeMsConfig, NoteSample,
};
use crate::drums::eval_drum_cross_sid_loss;
use crate::loss::{
    compute_audio_features, compute_audio_features_with_peak, compute_extra_layers_pitch_penalty,
    compute_patch_loss_ms, eval_fine_am_ring_penalty, RESID_PATCH_FLAG_IS_REF,
};
use crate::sid_model::{
    render_sidfont_sequence_stereo, render_sidfont_sequence_stereo_with_voices,
    FastGt2SidRenderer, FilterSpec, SidGenome, SidSequenceNote, SidSequenceRenderConfig,
    SidSequenceTier, SynthNoteParams,
};
use std::panic::AssertUnwindSafe;

/// Synthesizes a single `SidGenome` note into `out_buf`.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
///
/// # Safety
///
/// - `genome` must be non-null, aligned, and valid for reading one `SidGenome`.
/// - `filter` and `out_env_peak`, if non-null, must be aligned and valid for reading/writing one value.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome(
    genome: *const SidGenome,
    filter: *const FilterSpec,
    midi_pitch: i32,
    gate_sec: f32,
    velocity_dyn: f32,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    trim_test_f0: u8,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(g) = ptr_ref_checked(genome) else {
                return 0;
            };
            let f_opt = ptr_ref_checked(filter);
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, env_peak) = renderer.synthesize_genome(
                g,
                SynthNoteParams::new(midi_pitch, gate_sec as f64, velocity_dyn as f64, voices_mode),
                f_opt,
                trim_test_f0 != 0,
            );
            if let Some(ep_out) = ptr_mut_checked(out_env_peak) {
                *ep_out = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Synthesizes a single `SidGenome` note over an exact total duration (`total_sec > 0.0`, else
/// default `gate_sec + 0.45`) with optional AA decimation for exact 1:1 SF2/SID probe alignment
/// (including long dynamic drum tails up to `1.25 s`).
///
/// # Safety
///
/// - `genome` must be non-null, aligned, and valid for reading one `SidGenome`.
/// - `filter` and `out_env_peak`, if non-null, must be aligned and valid for reading/writing one value.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_exact(
    genome: *const SidGenome,
    filter: *const FilterSpec,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    velocity_dyn: f32,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    trim_test_f0: u8,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(g) = ptr_ref_checked(genome) else {
                return 0;
            };
            let f_opt = ptr_ref_checked(filter);
            let exact_sec = if total_sec.is_finite() && total_sec > 0.0 {
                Some((total_sec as f64).min(4.0))
            } else {
                None
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, env_peak) = renderer.synthesize_genome_with_len_exact_ex(
                g,
                midi_pitch,
                gate_sec as f64,
                velocity_dyn as f64,
                voices_mode,
                f_opt,
                trim_test_f0 != 0,
                enable_aa_decimation != 0,
                exact_sec,
                exact_sec,
            );
            if let Some(ep_out) = ptr_mut_checked(out_env_peak) {
                *ep_out = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Synthesizes a single `SidGenome` note into `out_buf` WITHOUT `peak > 1.0` normalization,
/// preserving real hardware filter resonance gain for loudness profiling and polyphonic mix evaluation.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
///
/// # Safety
///
/// - `genome` must be non-null, aligned, and valid for reading one `SidGenome`.
/// - `filter` and `out_env_peak`, if non-null, must be aligned and valid for reading/writing one value.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_raw(
    genome: *const SidGenome,
    filter: *const FilterSpec,
    midi_pitch: i32,
    gate_sec: f32,
    velocity_dyn: f32,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    trim_test_f0: u8,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(g) = ptr_ref_checked(genome) else {
                return 0;
            };
            let f_opt = ptr_ref_checked(filter);
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, env_peak) = renderer.synthesize_genome_raw(
                g,
                midi_pitch,
                gate_sec as f64,
                velocity_dyn as f64,
                voices_mode,
                f_opt,
                trim_test_f0 != 0,
            );
            if let Some(ep_out) = ptr_mut_checked(out_env_peak) {
                *ep_out = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Evaluates psychoacoustic patch loss between reference audio buffers and a candidate `SidGenome`
/// with optional anti-aliased decimation (`enable_aa_decimation`) and onset pre-roll alignment
/// (`enable_onset_align`). Returns `-1.0` if input pointers are invalid.
///
/// # Safety
///
/// - `ref_wavs` and `ref_lens` must each be valid for reading `num_samples` entries, and each
///   `ref_wavs[i]` must be valid for reading `ref_lens[i]` `f32` samples.
/// - `samples` must be valid for reading `num_samples` `NoteSample` values.
/// - `genome` must be non-null, aligned, and valid for reading one `SidGenome`; `filter`, if non-null,
///   must be valid for reading one `FilterSpec`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_loss_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    genome: *const SidGenome,
    filter: *const FilterSpec,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            let Some(g) = ptr_ref_checked(genome) else {
                return -1.0;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1.0;
            };
            let f_opt = ptr_ref_checked(filter);

            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                enable_onset_align != 0,
            ) else {
                return -1.0;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            eval_single_genome_ms_ex(
                g,
                samp_slice,
                &ref_feats,
                f_opt,
                voices_mode,
                multispeed,
                brightness,
                &renderer,
                enable_aa_decimation != 0,
                false,
            )
        }),
    )
}

/// Batch-evaluates `pair_count` `(SidGenome, FilterSpec)` pairs against a shared set of
/// `sample_count` reference audio buffers, computing `ref_feats` once.
/// Returns `0` on success, `-1` on invalid arguments.
///
/// # Safety
///
/// - `refs_ptrs` and `refs_lens` must each be valid for reading `sample_count` entries, with each
///   `refs_ptrs[i]` valid for reading `refs_lens[i]` `f32` samples.
/// - `samples` must be valid for reading `sample_count` `NoteSample` values.
/// - `genomes` and `filters` must each be valid for reading `pair_count` elements.
/// - `out_losses` must be valid for writing `pair_count` `f32` values.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_genome_loss_batch_ex(
    refs_ptrs: *const *const f32,
    refs_lens: *const usize,
    samples: *const NoteSample,
    sample_count: usize,
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    pair_count: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
    out_losses: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample_count == 0
                || sample_count > 64
                || pair_count == 0
                || pair_count > 65536
                || sample_rate == 0
                || !brightness.is_finite()
            {
                return -1;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, sample_count) else {
                return -1;
            };
            let Some(gen_slice) = slice_from_raw_checked(genomes, pair_count) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(filters, pair_count) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_losses, pair_count) else {
                return -1;
            };
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                refs_ptrs,
                refs_lens,
                samp_slice,
                sample_rate,
                enable_onset_align != 0,
            ) else {
                return -1;
            };

            let mut pairs = Vec::with_capacity(pair_count);
            for i in 0..pair_count {
                pairs.push((gen_slice[i], filt_slice[i]));
            }
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let aa_decim = enable_aa_decimation != 0;
            let use_par = autotune::use_rayon_parallel();
            let losses = eval_genome_filter_pairs_ms_ex(
                &pairs,
                samp_slice,
                &ref_feats,
                voices_mode,
                multispeed,
                brightness,
                &renderer,
                aa_decim,
                use_par,
                false,
            );
            if losses.len() != out_slice.len() {
                return -1;
            }
            out_slice.copy_from_slice(&losses);
            0
        }),
    )
}

/// Evaluates current psychoacoustic patch loss for 1-layer (dry, filtered, Same-Chip 2V/3V)
/// or multi-layer Cross-SID (2V/3V) melodic tiers against `ref_wavs`.
/// Returns `-1.0` on invalid arguments.
///
/// # Safety
///
/// - `ref_wavs`, `ref_lens`, and `samples` must be valid for reading `num_samples` entries, with each
///   `ref_wavs[i]` valid for reading `ref_lens[i]` `f32` samples.
/// - `genomes` must be valid for reading `num_layers` elements; optional `filters`, `detunes_cents`,
///   and `layer_vols`, if non-null, must each be valid for reading `num_layers` elements.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_cross_sid_loss_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detunes_cents: *const f32,
    layer_vols: *const u8,
    num_layers: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return -1.0;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1.0;
            };
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                enable_onset_align != 0,
            ) else {
                return -1.0;
            };
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detunes_cents, layer_vols, num_layers)
            else {
                return -1.0;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let aa_decim = enable_aa_decimation != 0;

            if num_layers == 1 {
                return eval_single_genome_ms_ex_with_fine_am(
                    layers[0].0,
                    samp_slice,
                    &ref_feats,
                    layers[0].1,
                    &renderer,
                    EvalGenomeMsConfig {
                        voices_mode,
                        multispeed,
                        brightness,
                        aa_decimation: aa_decim,
                        fast_f1: false,
                    },
                );
            }

            let mut cand_feats = Vec::with_capacity(num_samples);
            let mut dyns = Vec::with_capacity(num_samples);
            if voices_mode == 2 || voices_mode == 3 {
                let mut sf_opt: Option<&FilterSpec> = None;
                for layer in &layers {
                    if let Some(f) = layer.1 {
                        if f.filt_enabled != 0 && (f.filt_voice_mask & 0x07) != 0 {
                            sf_opt = Some(f);
                            break;
                        }
                    }
                }
                let mut vmask = 0u8;
                if let Some(sf) = sf_opt {
                    for (li, layer) in layers.iter().enumerate() {
                        if layer.1 == Some(sf) {
                            vmask |= 1u8 << li;
                        }
                    }
                }
                let exact_sec = autotune::uniform_exact_total_sec(samp_slice, &ref_feats);
                for s in samp_slice {
                    let mut dry_bufs: Vec<Vec<f32>> = Vec::with_capacity(layers.len());
                    let mut max_nf = 1usize;
                    let mut peak = 0.0f32;
                    for &(g, _f_opt, det, _vol) in &layers {
                        let (dry, nf, _t0, ep) = renderer
                            .synthesize_prefilter_dry_with_len_detuned_exact_ex(
                                g,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                false,
                                det,
                                aa_decim,
                                None,
                                exact_sec,
                            );
                        if nf > max_nf {
                            max_nf = nf;
                        }
                        if ep > peak {
                            peak = ep;
                        }
                        dry_bufs.push(dry);
                    }
                    let voice_refs: Vec<(&[f32], f32)> =
                        dry_bufs.iter().map(|b| (b.as_slice(), 1.0f32)).collect();
                    let mixed = renderer.apply_shared_single_sid_filter_ex(
                        &voice_refs,
                        max_nf,
                        sf_opt,
                        vmask,
                        aa_decim,
                        s.midi_pitch,
                    );
                    cand_feats.push(compute_audio_features(
                        &mixed,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        peak,
                    ));
                    dyns.push(s.velocity_dyn);
                }
            } else {
                for s in samp_slice {
                    let (mix, ep_max, raw_peak) =
                        render_cross_sid_mix_with_peak(&layers, s, &renderer, aa_decim);
                    cand_feats.push(compute_audio_features_with_peak(
                        &mix,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        ep_max,
                        Some(raw_peak),
                        RESID_PATCH_FLAG_IS_REF,
                    ));
                    dyns.push(s.velocity_dyn);
                }
            }
            let extra_gs: Vec<&SidGenome> = layers[1..].iter().map(|l| l.0).collect();
            compute_patch_loss_ms(
                &ref_feats,
                &cand_feats,
                layers[0].0,
                &dyns,
                brightness,
                ms_u8(multispeed),
            ) + eval_fine_am_ring_penalty(&ref_feats, &cand_feats)
                + compute_extra_layers_pitch_penalty(&ref_feats, &extra_gs)
        }),
    )
}

/// Evaluates current GM Drum loss (`drums.rs` dual-gate loss) for 1-layer (`dry_1v` / `filtered_1v`)
/// or 2/3-layer (`cross_sid_2v`) percussion tiers against `ref_wav`.
/// Returns `-1.0` on invalid arguments.
///
/// # Safety
///
/// - `ref_wav` must be valid for reading `ref_len` `f32` samples.
/// - `sample` must be non-null, aligned, and valid for reading one `NoteSample`.
/// - `genomes` must be valid for reading `num_layers` elements; optional `filters`, `detunes_cents`,
///   and `layer_vols`, if non-null, must each be valid for reading `num_layers` elements.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_drum_loss_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detunes_cents: *const f32,
    layer_vols: *const u8,
    num_layers: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return -1.0;
            }
            let Some(samp) = ptr_ref_checked(sample) else {
                return -1.0;
            };
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1.0;
            };
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detunes_cents, layer_vols, num_layers)
            else {
                return -1.0;
            };
            eval_drum_cross_sid_loss(
                wav_slice,
                samp,
                &layers,
                sample_rate,
                is_6581 != 0,
                multispeed,
                enable_aa_decimation != 0,
            )
        }),
    )
}

/// Renders a Cross-SID multi-layer note (`num_layers` in `1..=3`) over an exact total duration
/// (`total_sec > 0.0`, else default `gate_sec + 0.45`) into mono `f32` PCM for 1:1 SF2/SID alignment.
///
/// # Safety
///
/// - `genomes` must be valid for reading `num_layers` elements; optional `filters`, `detune_cents`,
///   and `layer_vol`, if non-null, must each be valid for reading `num_layers` elements.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_cross_sid_note_exact(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detune_cents: *const f32,
    layer_vol: *const u8,
    num_layers: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    velocity_dyn: f32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return 0;
            }
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detune_cents, layer_vol, num_layers)
            else {
                return 0;
            };
            let sample = NoteSample {
                midi_pitch,
                gate_sec,
                velocity_dyn,
            };
            let exact_sec = if total_sec.is_finite() && total_sec > 0.0 {
                Some((total_sec as f64).min(4.0))
            } else {
                None
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, _) = render_cross_sid_mix_exact(
                &layers,
                &sample,
                &renderer,
                enable_aa_decimation != 0,
                exact_sec,
            );
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Renders a Cross-SID multi-layer note (`num_layers` in `1..=3`) into interleaved stereo `f32`
/// (`L0, R0, L1, R1, ...`), applying `$D418` 4-bit volume (`1..=15`) and symmetric sustain-aware panning.
/// `detune_cents` may be null for `0.0` default per layer; `layer_vol` may be null for `15` default.
/// If `out_buf` is null or `out_len == 0`, returns required `f32` element count (`2 * frames`).
///
/// # Safety
///
/// - `genomes` must be valid for reading `num_layers` elements; optional `filters`, `detune_cents`,
///   and `layer_vol`, if non-null, must each be valid for reading `num_layers` elements.
/// - `out_buf`, if non-null and `out_len > 0`, must be valid for writing `out_len` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_cross_sid_note_stereo(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detune_cents: *const f32,
    layer_vol: *const u8,
    num_layers: usize,
    midi_pitch: i32,
    gate_sec: f32,
    velocity_dyn: f32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return 0;
            }
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detune_cents, layer_vol, num_layers)
            else {
                return 0;
            };
            let sample = NoteSample {
                midi_pitch,
                gate_sec,
                velocity_dyn,
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, _) =
                render_cross_sid_mix_stereo(&layers, &sample, &renderer, enable_aa_decimation != 0);
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Renders a stateful polyphonic / multi-channel sequence across up to 3 persistent reSID-fp
/// SID chips into interleaved stereo `f32` (`L0, R0, L1, R1, ...`), returning frames written
/// (or required stereo frame count if `out_interleaved_stereo` is null or `out_frames == 0`).
///
/// # Safety
///
/// - `tiers` must be valid for reading `n_tiers` `SidSequenceTier` entries.
/// - `layer_genomes` must be valid for reading `n_layers` elements; optional `layer_filters`,
///   `layer_detune_cents`, and `layer_vols`, if non-null, must each be valid for `n_layers` elements.
/// - `notes`, if non-null and `n_notes > 0`, must be valid for reading `n_notes` `SidSequenceNote` items.
/// - `out_interleaved_stereo`, if non-null and `out_frames > 0`, must be valid for writing
///   `out_frames * 2` `f32` samples.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sidfont_sequence_stereo(
    tiers: *const SidSequenceTier,
    n_tiers: usize,
    layer_genomes: *const SidGenome,
    layer_filters: *const FilterSpec,
    layer_detune_cents: *const f32,
    layer_vols: *const u8,
    n_layers: usize,
    notes: *const SidSequenceNote,
    n_notes: usize,
    total_sec: f32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    sample_rate: u32,
    out_interleaved_stereo: *mut f32,
    out_frames: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(t_slice) = slice_from_raw_checked(tiers, n_tiers) else {
                return 0;
            };
            let Some(layer_specs) = collect_sequence_layer_specs(
                layer_genomes,
                layer_filters,
                layer_detune_cents,
                layer_vols,
                n_layers,
            ) else {
                return 0;
            };
            let total_sec = if total_sec.is_finite() {
                total_sec.clamp(0.05, 600.0)
            } else {
                0.05
            };
            let sr = sample_rate.max(8000);
            let req_frames = ((total_sec as f64) * (sr as f64)).round().max(1.0) as usize;
            if out_interleaved_stereo.is_null() || out_frames == 0 {
                return req_frames;
            }

            let n_slice: &[SidSequenceNote] =
                slice_from_raw_checked(notes, n_notes).unwrap_or(&[]);

            let wav = render_sidfont_sequence_stereo(
                t_slice,
                &layer_specs,
                n_slice,
                SidSequenceRenderConfig {
                    total_sec,
                    is_6581: is_6581 != 0,
                    multispeed,
                    aa_decimation: enable_aa_decimation != 0,
                    sample_rate: sr,
                },
            );
            let frames_avail = wav.len() / 2;
            let copy_frames = frames_avail.min(out_frames);
            let copy_floats = copy_frames * 2;
            if copy_floats > 0 {
                let Some(dst) = slice_from_raw_mut_checked(out_interleaved_stereo, copy_floats)
                else {
                    return 0;
                };
                dst.copy_from_slice(&wav[..copy_floats]);
            }
            copy_frames
        }),
    )
}

/// Renders a SidFont sequence with true per-voice oscilloscope buffers (`3 * num_chips`) and plays it directly.
///
/// # Safety
///
/// - `tiers` must be valid for reading `n_tiers` `SidSequenceTier` entries.
/// - `layer_genomes` must be valid for reading `n_layers` elements; optional `layer_filters`,
///   `layer_detune_cents`, and `layer_vols`, if non-null, must each be valid for `n_layers` elements.
/// - `notes`, if non-null and `n_notes > 0`, must be valid for reading `n_notes` `SidSequenceNote` items.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_and_play_sidfont_sequence(
    tiers: *const SidSequenceTier,
    n_tiers: usize,
    layer_genomes: *const SidGenome,
    layer_filters: *const FilterSpec,
    layer_detune_cents: *const f32,
    layer_vols: *const u8,
    n_layers: usize,
    notes: *const SidSequenceNote,
    n_notes: usize,
    total_sec: f32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    sample_rate: u32,
    vice_stereo_mode: u8,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(t_slice) = slice_from_raw_checked(tiers, n_tiers) else {
                stop_audio();
                return 0;
            };
            let Some(layer_specs) = collect_sequence_layer_specs(
                layer_genomes,
                layer_filters,
                layer_detune_cents,
                layer_vols,
                n_layers,
            ) else {
                stop_audio();
                return 0;
            };
            let total_sec = if total_sec.is_finite() {
                total_sec.clamp(0.05, 600.0)
            } else {
                0.05
            };
            let sr = sample_rate.max(8000);
            let n_slice: &[SidSequenceNote] =
                slice_from_raw_checked(notes, n_notes).unwrap_or(&[]);

            let (mut wav, voice_bufs) = render_sidfont_sequence_stereo_with_voices(
                t_slice,
                &layer_specs,
                n_slice,
                SidSequenceRenderConfig {
                    total_sec,
                    is_6581: is_6581 != 0,
                    multispeed,
                    aa_decimation: enable_aa_decimation != 0,
                    sample_rate: sr,
                },
            );
            if vice_stereo_mode == 0 {
                for ch in wav.as_chunks_mut::<2>().0 {
                    let m = 0.5 * (ch[0] + ch[1]);
                    ch[0] = m;
                    ch[1] = m;
                }
            } else if vice_stereo_mode == 2 {
                for ch in wav.as_chunks_mut::<2>().0 {
                    let l = ch[0];
                    let r = ch[1];
                    ch[0] = (0.85 * l + 0.25 * r).clamp(-1.0, 1.0);
                    ch[1] = (0.85 * r + 0.25 * l).clamp(-1.0, 1.0);
                }
            }
            audio_player::set_vice_stereo_mode(vice_stereo_mode);
            let frames = audio_player::load_pcm_buffer_with_voices(wav, voice_bufs, sr);
            let _ = play_audio();
            frames
        }),
    )
}
