pub mod audio_player;
pub mod autotune;
pub mod cuda_backend;
pub mod drums;
pub mod live_synth;
pub mod loss;
pub mod resid_fp;
pub mod sf2_synth;
pub mod shared_opt;
pub mod sid_model;

use audio_player::{
    audio_status, export_current_wav, get_scope_and_spectrum, get_scope_and_spectrum_at,
    load_pcm_buffer, pause_audio, play_audio, render_midi_preview_pcm, render_sid_preview_pcm,
    seek_audio, set_audio_loop, set_audio_speed, stop_audio, MidiPreviewNote, SidPreviewNote,
};

use autotune::{
    eval_filter_grid_parallel, eval_single_genome_ex, focused_48k_coord_polish,
    optimize_instrument_sa, optimize_instrument_sa_ex, optimize_instrument_sa_top_k,
    optimize_melodic_same_chip_ex, refine_cross_sid_variants_ex, refine_instrument_variants_ex,
    refine_legato_retrigger, render_cross_sid_mix, render_cross_sid_mix_stereo,
    trim_preroll_silence, CrossSidVariantsResult, InstrumentVariantsResult, NoteSample,
    SearchOptions,
};
use drums::{
    eval_drum_cross_sid_loss, optimize_drum_cross_sid_2v, optimize_drum_cross_sid_3v,
    optimize_drum_patch_ex, optimize_drum_same_chip_2v, Drum2SidResult, Drum3SidResult,
};
use loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use rayon::prelude::*;
use resid_fp::downsample_2x_butterworth;
use sf2_synth::{render_fallback_probe, render_sf2_probe_with_vel};
pub use sid_model::{
    render_sidfont_sequence_stereo, FastGt2SidRenderer, FilterSpec, SequenceLayerSpec, SidGenome,
    SidSequenceNote, SidSequenceTier,
};
use std::ffi::CStr;
use std::os::raw::c_char;
use std::panic::{catch_unwind, AssertUnwindSafe, UnwindSafe};
use std::slice;

fn ffi_guard<T>(default: T, f: impl FnOnce() -> T + UnwindSafe) -> T {
    catch_unwind(f).unwrap_or(default)
}

unsafe fn slice_from_raw_checked<'a, T>(ptr: *const T, len: usize) -> Option<&'a [T]> {
    if ptr.is_null() || len == 0 {
        return None;
    }
    let bytes = len.checked_mul(std::mem::size_of::<T>())?;
    if bytes > isize::MAX as usize {
        return None;
    }
    if (ptr as usize) % std::mem::align_of::<T>() != 0 {
        return None;
    }
    Some(slice::from_raw_parts(ptr, len))
}

unsafe fn slice_from_raw_mut_checked<'a, T>(ptr: *mut T, len: usize) -> Option<&'a mut [T]> {
    if ptr.is_null() || len == 0 {
        return None;
    }
    let bytes = len.checked_mul(std::mem::size_of::<T>())?;
    if bytes > isize::MAX as usize {
        return None;
    }
    if (ptr as usize) % std::mem::align_of::<T>() != 0 {
        return None;
    }
    Some(slice::from_raw_parts_mut(ptr, len))
}

unsafe fn write_f32_out(wav: &[f32], out_buf: *mut f32, out_len: usize) -> usize {
    let Some(dst) = slice_from_raw_mut_checked(out_buf, out_len) else {
        return wav.len();
    };
    let copy_n = wav.len().min(dst.len());
    dst[..copy_n].copy_from_slice(&wav[..copy_n]);
    copy_n
}

unsafe fn build_scope_slices<'a>(
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) -> (&'a mut [f32], &'a mut [f32]) {
    let s_slice = slice_from_raw_mut_checked(out_scope, scope_len).unwrap_or(&mut []);
    let b_slice = slice_from_raw_mut_checked(out_bins, num_bins).unwrap_or(&mut []);
    (s_slice, b_slice)
}

#[no_mangle]
pub extern "C" fn chipforge_dsp_version() -> u32 {
    ffi_guard(0, AssertUnwindSafe(|| 1))
}

#[no_mangle]
pub extern "C" fn chipforge_cuda_available() -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if cuda_backend::global_cuda_engine().is_some() {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_set_worker_slot(slot: i32) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            autotune::set_worker_slot(slot);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_get_worker_subprogress(slot: i32) -> u64 {
    ffi_guard(0, AssertUnwindSafe(|| autotune::get_worker_subprogress(slot)))
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_midi_preview(
    sf2_path: *const c_char,
    notes: *const MidiPreviewNote,
    num_notes: usize,
    sample_rate: u32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(22050);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return load_pcm_buffer(Vec::new(), sr);
            };
            let sf2_opt = if sf2_path.is_null() {
                None
            } else {
                CStr::from_ptr(sf2_path).to_str().ok()
            };
            let pcm = render_midi_preview_pcm(sf2_opt, note_slice, sr);
            load_pcm_buffer(pcm, sr)
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_preview(
    notes: *const SidPreviewNote,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(22050);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return load_pcm_buffer(Vec::new(), sr);
            };
            let pcm = render_sid_preview_pcm(note_slice, sr, is_6581 != 0, multispeed);
            load_pcm_buffer(pcm, sr)
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_preview_voices(
    notes: *const SidPreviewNote,
    voice_indices: *const u8,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(22050);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return audio_player::load_pcm_buffer(Vec::new(), sr);
            };
            let v_slice = slice_from_raw_checked(voice_indices, num_notes).unwrap_or(&[]);
            let (pcm, voices) = audio_player::render_sid_preview_pcm_with_voices(
                note_slice,
                v_slice,
                sr,
                is_6581 != 0,
                multispeed,
            );
            audio_player::load_pcm_buffer_with_voices(pcm, voices, sr)
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_preview_voices_progressive(
    notes: *const SidPreviewNote,
    voice_indices: *const u8,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(22050);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return audio_player::load_pcm_buffer(Vec::new(), sr);
            };
            let v_slice = slice_from_raw_checked(voice_indices, num_notes).unwrap_or(&[]);
            audio_player::load_sid_preview_voices_progressive(
                note_slice,
                v_slice,
                sr,
                is_6581 != 0,
                multispeed,
            )
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_voice_scope(
    voice_idx: u32,
    out_scope: *mut f32,
    scope_len: usize,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(dst) = slice_from_raw_mut_checked(out_scope, scope_len) else {
                return 0;
            };
            if audio_player::get_voice_scope(voice_idx as usize, dst) {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_chip_scope(
    chip_idx: u32,
    out_scope: *mut f32,
    scope_len: usize,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(dst) = slice_from_raw_mut_checked(out_scope, scope_len) else {
                return 0;
            };
            if audio_player::get_chip_scope(chip_idx as usize, dst) {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_vice_stereo(mode: u8) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::set_vice_stereo_mode(mode);
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_live_note_on(
    note: *const SidPreviewNote,
    is_6581: u8,
    multispeed: i32,
    auto_release_sec: f32,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            if note.is_null() {
                return;
            }
            audio_player::live_note_on(&*note, is_6581 != 0, multispeed, auto_release_sec);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_live_note_off(pitch: i32) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::live_note_off(pitch);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_live_all_notes_off() {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::live_all_notes_off();
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_audition(
    note: *const SidPreviewNote,
    _sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if note.is_null() {
                audio_player::live_all_notes_off();
                return 0;
            }
            let n = *note;
            audio_player::live_note_on(&n, is_6581 != 0, multispeed, 0.0);
            1
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_audio_release_audition() {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::live_all_notes_off();
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_stereo_pcm(
    pcm: *const f32,
    frames: usize,
    sample_rate: u32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(total_floats) = frames.checked_mul(2) else {
                stop_audio();
                return 0;
            };
            let Some(pcm_slice) = slice_from_raw_checked(pcm, total_floats) else {
                stop_audio();
                return 0;
            };
            audio_player::load_pcm_buffer(pcm_slice.to_vec(), sample_rate.max(8000))
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_audio_play() -> u8 {
    ffi_guard(0, AssertUnwindSafe(|| if play_audio() { 1 } else { 0 }))
}

#[no_mangle]
pub extern "C" fn chipforge_audio_pause() {
    ffi_guard((), AssertUnwindSafe(|| pause_audio()));
}

#[no_mangle]
pub extern "C" fn chipforge_audio_stop() {
    ffi_guard((), AssertUnwindSafe(|| stop_audio()));
}

#[no_mangle]
pub extern "C" fn chipforge_audio_seek(frame_index: usize) {
    ffi_guard((), AssertUnwindSafe(|| seek_audio(frame_index)));
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_status(
    out_frame: *mut usize,
    out_total_frames: *mut usize,
    out_sample_rate: *mut u32,
    out_is_playing: *mut u8,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let (pos, total, sr, playing) = audio_status();
            if !out_frame.is_null() {
                *out_frame = pos;
            }
            if !out_total_frames.is_null() {
                *out_total_frames = total;
            }
            if !out_sample_rate.is_null() {
                *out_sample_rate = sr;
            }
            if !out_is_playing.is_null() {
                *out_is_playing = if playing { 1 } else { 0 };
            }
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_buffered_frames() -> usize {
    ffi_guard(0, AssertUnwindSafe(|| audio_player::buffered_audio_frames()))
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_scope(
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let (s_slice, b_slice) = build_scope_slices(out_scope, scope_len, out_bins, num_bins);
            get_scope_and_spectrum(s_slice, b_slice);
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_scope_at(
    frame_pos: usize,
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let (s_slice, b_slice) = build_scope_slices(out_scope, scope_len, out_bins, num_bins);
            get_scope_and_spectrum_at(frame_pos, s_slice, b_slice);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_loop(start_frame: usize, end_frame: usize) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| set_audio_loop(start_frame, end_frame)),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_speed(speed_pct: u32) {
    ffi_guard((), AssertUnwindSafe(|| set_audio_speed(speed_pct)));
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_export_wav(path: *const c_char) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if path.is_null() {
                return 0;
            }
            let Ok(p_str) = CStr::from_ptr(path).to_str() else {
                return 0;
            };
            if export_current_wav(p_str).is_ok() {
                1
            } else {
                0
            }
        }),
    )
}

/// Synthesizes a single `SidGenome` note into `out_buf`.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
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
            if genome.is_null() {
                return 0;
            }
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, env_peak) = renderer.synthesize_genome(
                g,
                midi_pitch,
                gate_sec as f64,
                velocity_dyn as f64,
                voices_mode,
                f_opt,
                trim_test_f0 != 0,
            );
            if !out_env_peak.is_null() {
                *out_env_peak = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Extended version of `chipforge_synth_genome` supporting 4x anti-aliased decimation
/// (`enable_aa_decimation != 0`) and an optional minimum total duration (`min_total_sec > 0.0`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_ex(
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
    enable_aa_decimation: u8,
    min_total_sec: f32,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if genome.is_null() {
                return 0;
            }
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let min_tot = if min_total_sec > 0.0 {
                Some(min_total_sec as f64)
            } else {
                None
            };
            let (wav, env_peak) = renderer.synthesize_genome_with_len_ex(
                g,
                midi_pitch,
                gate_sec as f64,
                velocity_dyn as f64,
                voices_mode,
                f_opt,
                trim_test_f0 != 0,
                enable_aa_decimation != 0,
                min_tot,
            );
            if !out_env_peak.is_null() {
                *out_env_peak = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Extended single-voice synthesis supporting fractional `detune_cents` (16-bit SID pitch),
/// 4x anti-aliased decimation (`enable_aa_decimation != 0`), and minimum duration (`min_total_sec > 0.0`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_detuned_ex(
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
    detune_cents: f32,
    enable_aa_decimation: u8,
    min_total_sec: f32,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if genome.is_null() {
                return 0;
            }
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };
            let f_enabled_opt = f_opt.filter(|f| f.filt_enabled != 0);
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let min_tot = if min_total_sec > 0.0 {
                Some(min_total_sec as f64)
            } else {
                None
            };
            let aa_decim = enable_aa_decimation != 0;
            let (dry, n_frames, has_t0, env_peak) = renderer
                .synthesize_prefilter_dry_with_len_detuned_ex(
                    g,
                    midi_pitch,
                    gate_sec as f64,
                    velocity_dyn as f64,
                    voices_mode,
                    trim_test_f0 != 0,
                    detune_cents,
                    aa_decim,
                    min_tot,
                );
            let wav = renderer.apply_filter_to_dry_ex(
                &dry,
                n_frames,
                has_t0,
                f_enabled_opt,
                g.role_ch,
                trim_test_f0 != 0,
                aa_decim,
            );
            if !out_env_peak.is_null() {
                *out_env_peak = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Evaluates psychoacoustic patch loss between reference audio buffers and a candidate `SidGenome`.
/// Returns a negative value (`-1.0`) if input pointers are invalid.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_loss(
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
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            chipforge_eval_loss_ex(
                ref_wavs,
                ref_lens,
                samples,
                num_samples,
                genome,
                filter,
                sample_rate,
                is_6581,
                multispeed,
                voices_mode,
                brightness,
                0,
                0,
            )
        }),
    )
}

unsafe fn build_ref_feats_from_ptrs(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samp_slice: &[NoteSample],
    sample_rate: u32,
    enable_onset_align: bool,
) -> Option<Vec<AudioFeatures>> {
    let num_samples = samp_slice.len();
    let wav_ptrs = slice_from_raw_checked(ref_wavs, num_samples)?;
    let lens = slice_from_raw_checked(ref_lens, num_samples)?;
    let mut ref_feats: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
    for i in 0..num_samples {
        let w_raw = slice_from_raw_checked(wav_ptrs[i], lens[i])?;
        let (w, effective_gate) = if enable_onset_align {
            let w_trim = trim_preroll_silence(w_raw, sample_rate);
            let trimmed_samples = w_raw.len().saturating_sub(w_trim.len());
            let trim_sec = trimmed_samples as f64 / (sample_rate.max(1) as f64);
            let eff_g = ((samp_slice[i].gate_sec as f64) - trim_sec).max(0.05);
            (w_trim, eff_g)
        } else {
            (w_raw, samp_slice[i].gate_sec as f64)
        };
        ref_feats.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(effective_gate),
            1.0,
        ));
    }
    Some(ref_feats)
}

unsafe fn collect_layer_tuples<'a>(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detunes_cents: *const f32,
    layer_vols: *const u8,
    num_layers: usize,
) -> Option<Vec<(&'a SidGenome, Option<&'a FilterSpec>, f32, u8)>> {
    let g_slice = slice_from_raw_checked(genomes, num_layers)?;
    let f_slice = slice_from_raw_checked(filters, num_layers);
    let d_slice = slice_from_raw_checked(detunes_cents, num_layers);
    let v_slice = slice_from_raw_checked(layer_vols, num_layers);
    let mut layers = Vec::with_capacity(num_layers);
    for k in 0..num_layers {
        let f_opt = f_slice.and_then(|fs| (fs[k].filt_enabled != 0).then_some(&fs[k]));
        let det = d_slice.map_or(0.0, |ds| ds[k]);
        let vol = v_slice.map_or(15, |vs| vs[k]);
        layers.push((&g_slice[k], f_opt, det, vol));
    }
    Some(layers)
}

unsafe fn collect_sequence_layer_specs(
    layer_genomes: *const SidGenome,
    layer_filters: *const FilterSpec,
    layer_detune_cents: *const f32,
    layer_vols: *const u8,
    n_layers: usize,
) -> Option<Vec<SequenceLayerSpec>> {
    let g_slice = slice_from_raw_checked(layer_genomes, n_layers)?;
    let f_slice = slice_from_raw_checked(layer_filters, n_layers);
    let d_slice = slice_from_raw_checked(layer_detune_cents, n_layers);
    let v_slice = slice_from_raw_checked(layer_vols, n_layers);
    let mut layer_specs = Vec::with_capacity(n_layers);
    for k in 0..n_layers {
        layer_specs.push(SequenceLayerSpec {
            genome: g_slice[k],
            filter: f_slice.map_or_else(FilterSpec::default, |fs| fs[k]),
            detune_cents: d_slice.map_or(0.0, |ds| ds[k]),
            vol: v_slice.map_or(15, |vs| vs[k]),
        });
    }
    Some(layer_specs)
}

/// Extended version of `chipforge_eval_loss` supporting anti-aliased decimation (`enable_aa_decimation`)
/// and onset pre-roll alignment (`enable_onset_align`).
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
            if genome.is_null() {
                return -1.0;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1.0;
            };
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };

            let Some(ref_feats) = build_ref_feats_from_ptrs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                enable_onset_align != 0,
            ) else {
                return -1.0;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            eval_single_genome_ex(
                g,
                samp_slice,
                &ref_feats,
                f_opt,
                voices_mode,
                brightness,
                &renderer,
                enable_aa_decimation != 0,
            )
        }),
    )
}

/// Evaluates current psychoacoustic patch loss for 1-layer (dry, filtered, Same-Chip 2V/3V)
/// or multi-layer Cross-SID (2V/3V) melodic tiers against `ref_wavs`.
/// Returns `-1.0` on invalid arguments.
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
            let Some(ref_feats) = build_ref_feats_from_ptrs(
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
                return eval_single_genome_ex(
                    layers[0].0,
                    samp_slice,
                    &ref_feats,
                    layers[0].1,
                    voices_mode,
                    brightness,
                    &renderer,
                    aa_decim,
                );
            }

            let mut cand_feats = Vec::with_capacity(num_samples);
            let mut dyns = Vec::with_capacity(num_samples);
            for s in samp_slice {
                let (mix, ep_max) = render_cross_sid_mix(&layers, s, &renderer, aa_decim);
                cand_feats.push(compute_audio_features(
                    &mix,
                    renderer.sr,
                    s.midi_pitch,
                    Some(s.gate_sec as f64),
                    ep_max,
                ));
                dyns.push(s.velocity_dyn);
            }
            compute_patch_loss(&ref_feats, &cand_feats, layers[0].0, &dyns, brightness)
        }),
    )
}

/// Evaluates current GM Drum loss (`drums.rs` dual-gate loss) for 1-layer (`dry_1v` / `filtered_1v`)
/// or 2/3-layer (`cross_sid_2v`) percussion tiers against `ref_wav`.
/// Returns `-1.0` on invalid arguments.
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
            if sample.is_null() || num_layers == 0 || num_layers > 3 {
                return -1.0;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1.0;
            };
            let samp = &*sample;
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

/// Optimizes an instrument `SidGenome` using coarse sweep + multi-restart Simulated Annealing + polish.
/// Returns `0` on success, `-1` on invalid arguments.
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
            if seed_genome.is_null() || out_best_genome.is_null() {
                return -1;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let seed_g = &*seed_genome;
            let f_opt = if section_filter.is_null() {
                None
            } else {
                Some(&*section_filter)
            };

            let Some(ref_feats) =
                build_ref_feats_from_ptrs(ref_wavs, ref_lens, samp_slice, sample_rate, false)
            else {
                return -1;
            };

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (init_l, best_l, best_g) = optimize_instrument_sa(
                samp_slice,
                &ref_feats,
                seed_g,
                f_opt,
                iterations as usize,
                task_seed,
                voices_mode,
                multispeed,
                brightness,
                &renderer,
            );
            *out_best_genome = best_g;
            if !out_init_loss.is_null() {
                *out_init_loss = init_l;
            }
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            0
        }),
    )
}

unsafe fn decode_search_options(opts: *const SearchOptions) -> SearchOptions {
    if opts.is_null() {
        return SearchOptions::default();
    }
    let expected_sz = std::mem::size_of::<SearchOptions>();
    let caller_sz = (opts as *const u32).read_unaligned() as usize;
    if caller_sz < 4 {
        return SearchOptions::default();
    }
    // Phase 3a 20-byte SearchOptions had 19 defined bytes + 1 trailing padding byte at offset 19.
    // Clamp copy_len to 19 when caller_sz == 20 so trailing padding cannot clobber enable_aa_decimation.
    let defined_caller_sz = if caller_sz == 20 { 19 } else { caller_sz };
    let copy_len = defined_caller_sz.min(expected_sz);
    let mut base = SearchOptions::default();
    std::ptr::copy_nonoverlapping(
        opts as *const u8,
        &mut base as *mut SearchOptions as *mut u8,
        copy_len,
    );
    base.struct_size = expected_sz as u32;
    base
}

unsafe fn prepare_trimmed_refs<'a>(
    wav_ptrs: &[*const f32],
    lens: &[usize],
    samp_slice: &[NoteSample],
    sample_rate: u32,
    enable_onset_align: bool,
) -> Option<(Vec<(&'a [f32], f64)>, Vec<AudioFeatures>)> {
    let n = samp_slice.len();
    let mut trimmed_refs: Vec<(&'a [f32], f64)> = Vec::with_capacity(n);
    for i in 0..n {
        let w_raw: &'a [f32] = slice_from_raw_checked(wav_ptrs[i], lens[i])?;
        let (w, effective_gate) = if enable_onset_align {
            let w_trim = trim_preroll_silence(w_raw, sample_rate);
            let trimmed_samples = w_raw.len().saturating_sub(w_trim.len());
            let trim_sec = trimmed_samples as f64 / (sample_rate.max(1) as f64);
            let eff_g = ((samp_slice[i].gate_sec as f64) - trim_sec).max(0.05);
            (w_trim, eff_g)
        } else {
            (w_raw, samp_slice[i].gate_sec as f64)
        };
        trimmed_refs.push((w, effective_gate));
    }

    let mut ref_feats_full: Vec<AudioFeatures> = Vec::with_capacity(n);
    for (i, &(w, eff_g)) in trimmed_refs.iter().enumerate() {
        ref_feats_full.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(eff_g),
            1.0,
        ));
    }
    Some((trimmed_refs, ref_feats_full))
}

/// Evaluates and co-tunes per-instrument `preferred_filter` + optional `2v`/`3v` multi-voice
/// variants (including 2-voice Ringmod/Sync `0x15`/`0x55`/`0x13`/`0x53` and 2v/3v detuned ensemble)
/// starting from an already-tuned `dry_winner` genome. Returns `0` on success, `-1` on invalid args.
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
            if dry_winner.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wavs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let search_opts = decode_search_options(opts);
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            *out_result = refine_instrument_variants_ex(
                &*dry_winner,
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

/// Optimizes Cross-SID 2-voice and 3-voice multi-filter layerings starting from the best 1v
/// `(base_g1, base_f1)` using Sequential Residual Layering + Alternating Block-Coordinate Polish.
/// Returns `0` on success, `-1` on invalid arguments.
/// Optimizes independent Single-SID `SameChip2v` & `SameChip3v` melodic tiers (#16)
/// with per-Voice `$D417` filter routing on top of a `CrossSidVariantsResult`.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_melodic_same_chip_ex(
    in_cross: *const CrossSidVariantsResult,
    base_1v_loss: f32,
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
            if in_cross.is_null() || out_res.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wav_ptrs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_wav_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let search_opts = decode_search_options(opts);
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            *out_res = optimize_melodic_same_chip_ex(
                &*in_cross,
                base_1v_loss,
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

#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_cross_sid_variants_ex(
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
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if base_g1.is_null() || out_res.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wav_ptrs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_wav_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let search_opts = decode_search_options(opts);
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let f1 = if base_f1.is_null() {
                FilterSpec::default()
            } else {
                *base_f1
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            *out_res = refine_cross_sid_variants_ex(
                &*base_g1,
                &f1,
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

/// Renders a Cross-SID multi-layer note (`num_layers` in `1..=3`) using the exact same
/// single-chip `synthesize_prefilter_dry_detuned_ex` + `apply_filter_to_dry_ex` + hardware-exact
/// `$D418` 4-bit volume (`1..=15`) weighted sum path as the Cross-SID optimizer.
/// `detune_cents` may be null for `0.0` default per layer; `layer_vol` may be null for `15` default.
/// If `out_buf` is null or `out_len == 0`, returns required length.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_cross_sid_note(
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
                render_cross_sid_mix(&layers, &sample, &renderer, enable_aa_decimation != 0);
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Renders a Cross-SID multi-layer note (`num_layers` in `1..=3`) into interleaved stereo `f32`
/// (`L0, R0, L1, R1, ...`), applying `$D418` 4-bit volume (`1..=15`) and symmetric sustain-aware panning.
/// `detune_cents` may be null for `0.0` default per layer; `layer_vol` may be null for `15` default.
/// If `out_buf` is null or `out_len == 0`, returns required `f32` element count (`2 * frames`).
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
                total_sec,
                is_6581 != 0,
                multispeed,
                enable_aa_decimation != 0,
                sr,
            );
            let frames_avail = wav.len() / 2;
            let copy_frames = frames_avail.min(out_frames);
            let copy_floats = copy_frames * 2;
            if copy_floats > 0 {
                let Some(dst) =
                    slice_from_raw_mut_checked(out_interleaved_stereo, copy_floats)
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

            let (mut wav, voice_bufs) = crate::sid_model::render_sidfont_sequence_stereo_with_voices(
                t_slice,
                &layer_specs,
                n_slice,
                total_sec,
                is_6581 != 0,
                multispeed,
                enable_aa_decimation != 0,
                sr,
            );
            if vice_stereo_mode == 0 {
                for ch in wav.chunks_exact_mut(2) {
                    let m = 0.5 * (ch[0] + ch[1]);
                    ch[0] = m;
                    ch[1] = m;
                }
            } else if vice_stereo_mode == 2 {
                for ch in wav.chunks_exact_mut(2) {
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

/// Extended version of `chipforge_optimize_instrument` accepting `SearchOptions` (null => defaults).
/// Returns `0` on success, `-1` on invalid arguments.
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
            if seed_genome.is_null() || out_best_genome.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wavs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let seed_g = &*seed_genome;
            let f_opt = if section_filter.is_null() {
                None
            } else {
                Some(&*section_filter)
            };

            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let (init_l, best_l, best_g) =
                if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
                    let half_sr = (sample_rate / 2).max(8000);
                    let aa_decim = search_opts.enable_aa_decimation != 0;

                    let mut ref_feats_half: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
                    for (i, &(w_full, eff_g)) in trimmed_refs.iter().enumerate() {
                        let w_half = downsample_2x_butterworth(w_full, sample_rate);
                        ref_feats_half.push(compute_audio_features(
                            &w_half,
                            half_sr,
                            samp_slice[i].midi_pitch,
                            Some(eff_g),
                            1.0,
                        ));
                    }

                    let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
                    let renderer_full =
                        FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);

                    let init_loss_full = eval_single_genome_ex(
                        seed_g,
                        samp_slice,
                        &ref_feats_full,
                        f_opt,
                        voices_mode,
                        brightness,
                        &renderer_full,
                        aa_decim,
                    );

                    let (_init_half, _best_half, _best_g_half, top_cands) =
                        optimize_instrument_sa_top_k(
                            samp_slice,
                            &ref_feats_half,
                            seed_g,
                            f_opt,
                            iterations as usize,
                            task_seed,
                            voices_mode,
                            multispeed,
                            brightness,
                            &renderer_half,
                            &search_opts,
                            6,
                        );

                    let eval_top = |(idx, &cand): (usize, &SidGenome)| {
                        let l = eval_single_genome_ex(
                            &cand,
                            samp_slice,
                            &ref_feats_full,
                            f_opt,
                            voices_mode,
                            brightness,
                            &renderer_full,
                            aa_decim,
                        );
                        (l, idx, cand)
                    };
                    let scored_full: Vec<(f32, usize, SidGenome)> =
                        if crate::autotune::should_use_rayon(search_opts.max_inner_threads) {
                            top_cands.par_iter().enumerate().map(eval_top).collect()
                        } else {
                            top_cands.iter().enumerate().map(eval_top).collect()
                        };

                    let mut best_full_loss = init_loss_full;
                    let mut best_full_genome = *seed_g;
                    for (l, _idx, cand) in scored_full {
                        if l < best_full_loss {
                            best_full_loss = l;
                            best_full_genome = cand;
                        }
                    }

                    let (polished_l, polished_g) = focused_48k_coord_polish(
                        best_full_genome,
                        best_full_loss,
                        samp_slice,
                        &ref_feats_full,
                        f_opt,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_full,
                        &search_opts,
                    );
                    (init_loss_full, polished_l, polished_g)
                } else {
                    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                    optimize_instrument_sa_ex(
                        samp_slice,
                        &ref_feats_full,
                        seed_g,
                        f_opt,
                        iterations as usize,
                        task_seed,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer,
                        &search_opts,
                    )
                };
            *out_best_genome = best_g;
            if !out_init_loss.is_null() {
                *out_init_loss = init_l;
            }
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            0
        }),
    )
}

/// Evaluates a grid of `FilterSpec` candidates in parallel using `rayon`.
/// `genomes` may have length `1` (shared across all samples) or `num_samples`.
/// Returns `0` on success, `-1` on invalid arguments.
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

            let Some(ref_feats) =
                build_ref_feats_from_ptrs(ref_wavs, ref_lens, samp_slice, sample_rate, false)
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

unsafe fn render_sf2_probe_internal(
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
    let progs_slice: &[i32] = slice_from_raw_checked(progs, num_progs).unwrap_or(&[]);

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
        match render_sf2_probe_with_vel(
            sf2_str,
            progs_slice,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            perc,
            velocity,
        ) {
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
            render_sf2_probe_internal(
                sf2_path,
                progs,
                num_progs,
                midi_pitch,
                gate_sec,
                total_sec,
                sample_rate,
                is_perc,
                vel,
                out_buf,
                out_len,
            )
        }),
    )
}

/// Velocity-aware variant of `chipforge_render_sf2_probe` taking an explicit MIDI velocity (`1..=127`).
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
            render_sf2_probe_internal(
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
            )
        }),
    )
}

/// Optimizes a single SID percussion patch (when `enable_filter != 0`, includes per-drum HP/BP/LP
/// filter co-tuning, RingMod/Hard-Sync partials, 4x anti-aliased rendering, and dynamic tail length)
/// against `ref_wav`. Returns `0` on success, `-1` on invalid arguments.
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
            if sample.is_null() || seed_genome.is_null() || out_genome.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            let samp = &*sample;
            let seed_g = &*seed_genome;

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
            *out_genome = best_g;
            if !out_filter.is_null() {
                *out_filter = best_f;
            }
            if !out_init_loss.is_null() {
                *out_init_loss = init_l;
            }
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            0
        }),
    )
}

/// Optimizes a 2-SID percussion patch (Layer 1 = best 1v `(g1, f1)` at vol 15, Layer 2 =
/// independent 2nd SID `(g2, f2)` at 4-bit `$D418` `vol2` in `1..=15`).
/// Returns `0` on success, `-1` on invalid arguments.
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
            if sample.is_null() || seed_genome.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            *out_result = optimize_drum_cross_sid_2v(
                wav_slice,
                &*sample,
                &*seed_genome,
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

/// Optimizes a Single-SID `SameChip2v` drum with per-Voice `$D417` routing (both directions + DRY layer polish).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_same_chip_2v_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    in_res2: *const Drum2SidResult,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    out_result: *mut Drum2SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample.is_null() || in_res2.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            *out_result = optimize_drum_same_chip_2v(
                wav_slice,
                &*sample,
                &*in_res2,
                sample_rate,
                is_6581 != 0,
                multispeed,
            );
            0
        }),
    )
}

/// Optimizes a 3rd Cross-SID drum layer on top of an existing `Drum2SidResult` (`in_res2`).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_3sid_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    in_res2: *const Drum2SidResult,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    out_result: *mut Drum3SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample.is_null() || in_res2.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            *out_result = optimize_drum_cross_sid_3v(
                wav_slice,
                &*sample,
                &*in_res2,
                sample_rate,
                is_6581 != 0,
                multispeed,
            );
            0
        }),
    )
}

/// Refines legato retrigger behavior (No-HR `0x81`/`0x82` LFSR-safe `D <= R <= A` vs HR `0x02`)
/// using stateful 3-note sequence synthesis. Returns `0` on success, `-1` on invalid arguments.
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
            if sample.is_null() || genome.is_null() || out_genome.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            let samp = &*sample;
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };

            let refined = refine_legato_retrigger(
                wav_slice,
                samp,
                g,
                f_opt,
                sample_rate,
                is_6581 != 0,
                multispeed,
                brightness,
            );
            *out_genome = refined;
            0
        }),
    )
}

#[cfg(test)]
mod ffi_tests;
